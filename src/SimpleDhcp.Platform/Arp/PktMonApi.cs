using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SimpleDhcp.Platform;

/// <summary>
/// Windows에 들어 있는 Packet Monitor API(pktmonapi.dll). 헤더와 import 라이브러리가 없어 실행 중에 불러온다
/// (learn.microsoft.com/windows/win32/pktmon). 관리자 권한이 필요하다. 세션을 새로 만들어 쓰므로 다른 프로그램의
/// 수집과 pktmon의 필터는 바뀌지 않으며, 자료를 파일로 남기지 않는다. 세션은 프로세스가 끝나면 핸들과 함께 닫힌다.
/// </summary>
internal sealed unsafe class PktMonApi : IPktMonApi
{
    private const uint ApiVersion = 0x00010000;
    private const ushort EtherArp = 0x0806;
    // 구조체 크기보다 넉넉히 잡아 DLL이 더 읽어도 0이 되게 한다
    private const int ConstraintSize = 512, IsPresentAt = 128, EtherTypeAt = 146, EtherTypePresent = 1 << 3;
    private const int TruncationSize = 128, MaxData = 16 * 1024, MaxSources = 1 << 22;

    /// <summary>PACKETMONITOR_PROTOCOL_CONSTRAINT: EtherType이 ARP인 것만.</summary>
    public static byte[] ArpConstraint()
    {
        var result = new byte[ConstraintSize];
        // Name[64]
        System.Text.Encoding.Unicode.GetBytes("SimpleDhcp ARP").CopyTo(result, 0);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(IsPresentAt), EtherTypePresent);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(EtherTypeAt), EtherArp);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamConfiguration
    {
        public nint UserContext, EventCallback, DataCallback;
        public ushort BufferSizeMultiplier, TruncationSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataDescriptor
    {
        public byte* Data;
        public uint DataSize, MetadataOffset, PacketOffset, PacketLength, MissedWrite, MissedRead;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DataCallback(nint context, DataDescriptor* data);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallback(nint context, byte* info, int kind);

    [SupportedOSPlatform("windows")]
    private sealed class Capture : IPktMonCapture
    {
        private const int EventStopped = 1, EventFatal = 2;

        private readonly delegate* unmanaged<uint, void*, nint*, int> _initialize;
        private readonly delegate* unmanaged<nint, void> _uninitialize, _closeSession, _closeStream;
        private readonly delegate* unmanaged<nint, char*, nint*, int> _createSession;
        private readonly delegate* unmanaged<nint, byte*, int> _addConstraint;
        private readonly delegate* unmanaged<nint, StreamConfiguration*, nint*, int> _createStream;
        private readonly delegate* unmanaged<nint, nint, int> _attach;
        private readonly delegate* unmanaged<nint, byte, int> _setActive;
        private readonly delegate* unmanaged<nint, int, byte, nuint, nuint*, byte*, int> _enumSources;

        // 네이티브가 부르는 동안 살아 있어야 한다
        private readonly DataCallback _onData;
        private readonly EventCallback _onEvent;
        private readonly Lock _gate = new();
        private nint _handle, _session, _stream;
        private volatile bool _closing;

        public Capture(Action<PktMonPacket> packet, Action<string> broken)
        {
            // 관리자 프로세스이므로 System32의 것만 불러온다
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "pktmonapi.dll"), out var library))
                throw new IOException("Packet Monitor API is not available");
            nint Export(string name) => NativeLibrary.TryGetExport(library, name, out var address)
                ? address : throw new IOException($"Packet Monitor API has no {name}");
            _initialize = (delegate* unmanaged<uint, void*, nint*, int>)Export("PacketMonitorInitialize");
            _uninitialize = (delegate* unmanaged<nint, void>)Export("PacketMonitorUninitialize");
            _createSession = (delegate* unmanaged<nint, char*, nint*, int>)Export("PacketMonitorCreateLiveSession");
            _closeSession = (delegate* unmanaged<nint, void>)Export("PacketMonitorCloseSessionHandle");
            _addConstraint = (delegate* unmanaged<nint, byte*, int>)Export("PacketMonitorAddCaptureConstraint");
            _createStream = (delegate* unmanaged<nint, StreamConfiguration*, nint*, int>)Export("PacketMonitorCreateRealtimeStream");
            _closeStream = (delegate* unmanaged<nint, void>)Export("PacketMonitorCloseRealtimeStream");
            _attach = (delegate* unmanaged<nint, nint, int>)Export("PacketMonitorAttachOutputToSession");
            _setActive = (delegate* unmanaged<nint, byte, int>)Export("PacketMonitorSetSessionActive");
            _enumSources = (delegate* unmanaged<nint, int, byte, nuint, nuint*, byte*, int>)Export("PacketMonitorEnumDataSources");

            _onData = (_, data) =>
            {
                // 네이티브 콜백에서 예외가 나가면 프로세스가 끝난다
                try
                {
                    if (_closing || data is null || data->Data is null || data->DataSize > MaxData) return;
                    if (PktMonEvent.TryRead(new ReadOnlySpan<byte>(data->Data, (int)data->DataSize),
                            data->MetadataOffset, data->PacketOffset, data->PacketLength, out var read))
                        packet(read!);
                }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.TraceWarning("Cannot read a captured packet: {0}", e.Message);
                }
            };
            _onEvent = (_, info, kind) =>
            {
                try
                {
                    if (_closing || kind is not (EventStopped or EventFatal)) return;
                    // PACKETMONITOR_STREAM_STOP_INFO_OUT: IsFatalError 뒤 4바이트 위치의 Reason
                    var reason = info is null ? 0 : *(uint*)(info + 4);
                    broken(string.Create(CultureInfo.InvariantCulture, $"Packet Monitor stream stopped ({kind}, {reason})"));
                }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.TraceWarning("Cannot handle a capture event: {0}", e.Message);
                }
            };

            try
            {
                Open();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Open()
        {
            nint handle = 0, session = 0, stream = 0;
            Check(_initialize(ApiVersion, null, &handle), "PacketMonitorInitialize");
            _handle = handle;
            var name = string.Create(CultureInfo.InvariantCulture, $"SimpleDhcp-ARP-{Environment.ProcessId}");
            fixed (char* text = name) Check(_createSession(_handle, text, &session), "PacketMonitorCreateLiveSession");
            _session = session;
            fixed (byte* constraint = ArpConstraint())
                Check(_addConstraint(_session, constraint), "PacketMonitorAddCaptureConstraint");
            var configuration = new StreamConfiguration
            {
                EventCallback = Marshal.GetFunctionPointerForDelegate(_onEvent),
                DataCallback = Marshal.GetFunctionPointerForDelegate(_onData),
                BufferSizeMultiplier = 1,
                TruncationSize = TruncationSize,
            };
            Check(_createStream(_handle, &configuration, &stream), "PacketMonitorCreateRealtimeStream");
            _stream = stream;
            Check(_attach(_session, _stream), "PacketMonitorAttachOutputToSession");
            Check(_setActive(_session, 1), "PacketMonitorSetSessionActive");
        }

        private static void Check(int result, string what)
        {
            if (result < 0) throw new IOException(string.Create(CultureInfo.InvariantCulture, $"{what} failed with 0x{result:X8}"));
        }

        public IReadOnlyList<PktMonSource> Sources()
        {
            lock (_gate)
            {
                if (_handle == 0) throw new IOException("Packet Monitor is closed");
                nuint needed = 0;
                // 크기만 묻는다. 버퍼가 없어 실패 코드가 올 수 있다. 필터 지점까지 보려고 숨은 것도 받는다
                var result = _enumSources(_handle, 0, 1, 0, &needed, null);
                if (needed == 0 || needed > MaxSources) Check(result < 0 ? result : unchecked((int)0x80004005), "PacketMonitorEnumDataSources");
                var buffer = GC.AllocateArray<byte>((int)needed, pinned: true);
                fixed (byte* start = buffer)
                {
                    Check(_enumSources(_handle, 0, 1, needed, &needed, start), "PacketMonitorEnumDataSources");
                    return PktMonSources.Parse(buffer, (ulong)start);
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closing = true;
                // 켠 순서의 반대. 끄면 돌아오기 전에 수집이 그친다
                if (_session != 0)
                {
                    var result = _setActive(_session, 0);
                    if (result < 0) System.Diagnostics.Trace.TraceWarning("Cannot stop the capture: 0x{0:X8}", result);
                    _closeSession(_session);
                }
                if (_stream != 0) _closeStream(_stream);
                if (_handle != 0) _uninitialize(_handle);
                (_session, _stream, _handle) = (0, 0, 0);
            }
            GC.KeepAlive(_onData);
            GC.KeepAlive(_onEvent);
        }
    }

    public IPktMonCapture Start(Action<PktMonPacket> packet, Action<string> broken)
        => OperatingSystem.IsWindows() ? new Capture(packet, broken)
            : throw new PlatformNotSupportedException("Packet Monitor is available on Windows only");
}
