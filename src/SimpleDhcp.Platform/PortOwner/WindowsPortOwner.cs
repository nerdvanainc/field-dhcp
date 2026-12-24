using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SimpleDhcp.Platform;

[StructLayout(LayoutKind.Sequential)]
internal struct MibUdpRowOwnerPid
{
    public uint LocalAddr;
    public uint LocalPort; // 앞의 2바이트가 네트워크 바이트 순서의 포트다
    public uint OwningPid;
}

internal sealed partial class WindowsPortOwner(Func<byte[]> readTable, Func<int, string?> processName) : IPortOwner
{
    private const int RowSize = 12, AfInet = 2, UdpTableOwnerPid = 1, InsufficientBuffer = 122;

    public string? Describe(int udpPort)
    {
        var table = readTable();
        if (table.Length < 4) return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        for (var i = 0; i < count && 4 + (i + 1) * RowSize <= table.Length; i++)
        {
            var row = table.AsSpan(4 + i * RowSize, RowSize);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[4..]) != udpPort) continue;
            var pid = (int)BinaryPrimitives.ReadUInt32LittleEndian(row[8..]);
            return $"{processName(pid) ?? "unknown"} (PID {pid})";
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    public static byte[] ReadUdpTable()
    {
        var size = 0;
        var buffer = Array.Empty<byte>();
        // 크기를 묻는 사이에 표가 커질 수 있어 몇 번 다시 한다
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var code = GetExtendedUdpTable(buffer, ref size, false, AfInet, UdpTableOwnerPid, 0);
            if (code == 0) return buffer;
            if (code != InsufficientBuffer) throw new Win32Exception(code, $"GetExtendedUdpTable failed with error {code}");
            buffer = new byte[size];
        }
        return [];
    }

    public static string? ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetExtendedUdpTable(byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);
}
