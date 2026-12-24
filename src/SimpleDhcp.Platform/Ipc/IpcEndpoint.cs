using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SimpleDhcp.Platform;

/// <summary>화면 쪽이 여는 통로. 연결은 하나만 받는다.</summary>
internal interface IIpcListener : IDisposable
{
    /// <summary>파이프 이름 또는 소켓 경로. 권한 프로세스에 인자로 넘긴다.</summary>
    string Address { get; }
    /// <summary>상대가 기대한 것이 아니면 연결을 닫고 null.</summary>
    Task<Stream?> AcceptAsync(int processId, CancellationToken cancel);
}

/// <summary>Windows는 named pipe와 상대 PID, Linux는 Unix 소켓과 SO_PEERCRED의 uid로 상대를 확인한다.</summary>
internal static partial class IpcEndpoint
{
    private const string PipePrefix = "SimpleDhcp-";
    private const int SolSocket = 1, SoPeerCred = 17; // Linux x64, arm64

    /// <param name="peerUid">Linux에서 접속해야 할 상대의 uid. 운영에서는 0(root).</param>
    public static IIpcListener Listen(uint peerUid = 0)
        => OperatingSystem.IsWindows() ? new PipeListener() : new SocketListener(peerUid);

    /// <summary>권한 쪽에서 접속한다. 서버가 기대한 상대가 아니면 null.</summary>
    /// <param name="parentPid">Windows에서 파이프 서버여야 하는 PID.</param>
    /// <param name="expectedUid">Linux에서 서버여야 하는 uid.</param>
    public static async Task<Stream?> ConnectAsync(string address, int parentPid, uint expectedUid, CancellationToken cancel)
    {
        if (OperatingSystem.IsWindows())
        {
            // 상대가 이 프로세스의 관리자 권한을 빌려 쓰지 못하게 Anonymous로 연다
            var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Anonymous);
            try
            {
                await pipe.ConnectAsync(cancel).ConfigureAwait(false);
                if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) && server == (uint)parentPid) return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), cancel).ConfigureAwait(false);
            if (PeerUid(socket) == expectedUid) return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        socket.Dispose();
        return null;
    }

    private static uint PeerUid(Socket socket)
    {
        // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
        Span<byte> credentials = stackalloc byte[12];
        if (socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) != credentials.Length)
            throw new IOException("Cannot read the peer credentials");
        return BinaryPrimitives.ReadUInt32LittleEndian(credentials[4..]);
    }

    /// <summary>
    /// 현재 사용자와 Administrators만 허용한다. 다른 관리자 계정으로 승인한 권한 프로세스도 접속해야 한다.
    /// 원격 접속은 NETWORK 거부로 막는다.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    private static string RandomName() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    [SupportedOSPlatform("windows")]
    private sealed class PipeListener : IIpcListener
    {
        private readonly NamedPipeServerStream _pipe;
        private bool _handedOut;

        public string Address { get; } = PipePrefix + RandomName();

        public PipeListener()
            => _pipe = NamedPipeServerStreamAcl.Create(Address, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, LineChannel.MaxMessage, LineChannel.MaxMessage,
                CreatePipeSecurity());

        public async Task<Stream?> AcceptAsync(int processId, CancellationToken cancel)
        {
            await _pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var client) || client != (uint)processId)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            _handedOut = true;
            return _pipe;
        }

        public void Dispose()
        {
            if (!_handedOut) _pipe.Dispose();
        }
    }

    private sealed class SocketListener : IIpcListener
    {
        private readonly uint _peerUid;
        private readonly string _folder;
        private readonly Socket _socket;

        public string Address { get; }

        public SocketListener(uint peerUid)
        {
            _peerUid = peerUid;
            // 소켓 경로는 108바이트를 넘을 수 없어 짧게 만든다
            var parent = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 and < 40 } runtime
                && Directory.Exists(runtime) ? runtime : "/tmp";
            _folder = Path.Combine(parent, "sdhcp-" + RandomName());
            if (!OperatingSystem.IsWindows())
                Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Address = Path.Combine(_folder, "s");
            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                _socket.Bind(new UnixDomainSocketEndPoint(Address));
                _socket.Listen(1);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public async Task<Stream?> AcceptAsync(int processId, CancellationToken cancel)
        {
            var client = await _socket.AcceptAsync(cancel).ConfigureAwait(false);
            // 하나를 받으면 통로를 없앤다
            Dispose();
            if (PeerUid(client) == _peerUid) return new NetworkStream(client, ownsSocket: true);
            client.Dispose();
            return null;
        }

        public void Dispose()
        {
            _socket.Dispose();
            try
            {
                File.Delete(Address);
                Directory.Delete(_folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 이미 지웠다
            }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}
