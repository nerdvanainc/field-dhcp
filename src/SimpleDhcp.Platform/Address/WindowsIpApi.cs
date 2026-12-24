using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SimpleDhcp.Platform;

/// <summary>NL_DAD_STATE.</summary>
internal enum DadState { Invalid, Tentative, Duplicate, Deprecated, Preferred }

/// <summary>임시 주소를 다루는 IP Helper 호출. 반환값은 Win32 오류 코드다.</summary>
internal interface IWindowsIpApi
{
    int Add(Guid adapter, IPAddress address, int prefix);
    /// <summary>주소가 어댑터에 없거나 어댑터가 없으면 null.</summary>
    DadState? GetState(Guid adapter, IPAddress address);
    int Delete(Guid adapter, IPAddress address);
    bool IsLinkUp(Guid adapter);
    /// <summary>그 주소가 DHCP로 받은 것인지. 프로그램이 추가한 주소는 수동(Manual)이다.</summary>
    bool IsFromDhcp(Guid adapter, IPAddress address);
}

/// <summary>MIB_UNICASTIPADDRESS_ROW의 IPv4 부분. 크기와 오프셋은 시험이 확인한다.</summary>
[StructLayout(LayoutKind.Explicit, Size = 80)]
internal struct MibUnicastIpAddressRow
{
    [FieldOffset(0)] public ushort Family;        // SOCKADDR_INET.si_family
    [FieldOffset(4)] public uint Ipv4Address;     // sin_addr, 네트워크 바이트 순서 그대로
    [FieldOffset(32)] public ulong InterfaceLuid;
    [FieldOffset(40)] public uint InterfaceIndex;
    [FieldOffset(44)] public int PrefixOrigin;
    [FieldOffset(48)] public int SuffixOrigin;
    [FieldOffset(52)] public uint ValidLifetime;
    [FieldOffset(56)] public uint PreferredLifetime;
    [FieldOffset(60)] public byte OnLinkPrefixLength;
    [FieldOffset(61)] public byte SkipAsSource;
    [FieldOffset(64)] public int DadState;
    [FieldOffset(68)] public uint ScopeId;
    [FieldOffset(72)] public long CreationTimeStamp;
}

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsIpApi : IWindowsIpApi
{
    private const ushort AfInet = 2;
    private const int NotFound = 1168, PrefixOriginDhcp = 3;

    public int Add(Guid adapter, IPAddress address, int prefix)
    {
        if (ConvertInterfaceGuidToLuid(in adapter, out var luid) != 0) return NotFound;
        InitializeUnicastIpAddressEntry(out var row);
        Fill(ref row, luid, address);
        row.OnLinkPrefixLength = (byte)prefix;
        return CreateUnicastIpAddressEntry(in row);
    }

    public DadState? GetState(Guid adapter, IPAddress address)
        => Get(adapter, address) is { } row ? (DadState)row.DadState : null;

    public bool IsFromDhcp(Guid adapter, IPAddress address)
        => Get(adapter, address) is { PrefixOrigin: PrefixOriginDhcp };

    private static MibUnicastIpAddressRow? Get(Guid adapter, IPAddress address)
    {
        if (ConvertInterfaceGuidToLuid(in adapter, out var luid) != 0) return null;
        var row = new MibUnicastIpAddressRow();
        Fill(ref row, luid, address);
        var code = GetUnicastIpAddressEntry(ref row);
        // 어댑터가 사라지면 2(파일 없음)나 1168이 온다
        if (code is NotFound or 2) return null;
        if (code != 0) throw new Win32Exception(code, $"GetUnicastIpAddressEntry failed with error {code}");
        return row;
    }

    public int Delete(Guid adapter, IPAddress address)
    {
        if (ConvertInterfaceGuidToLuid(in adapter, out var luid) != 0) return NotFound;
        var row = new MibUnicastIpAddressRow();
        Fill(ref row, luid, address);
        return DeleteUnicastIpAddressEntry(in row);
    }

    public bool IsLinkUp(Guid adapter) => NetworkInterface.GetAllNetworkInterfaces()
        .Any(n => Guid.TryParse(n.Id, out var id) && id == adapter && n.OperationalStatus == OperationalStatus.Up);

    /// <summary>사용자가 어댑터 설정에 직접 넣은 고정 IP인지. 임시 주소는 레지스트리에 남지 않는다.</summary>
    public static bool IsPersistedStatic(string adapterId, IPAddress address)
    {
        if (!Guid.TryParse(adapterId, out var id)) return false;
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{id:B}");
        if (key?.GetValue("EnableDHCP") is int dhcp && dhcp != 0) return false;
        return key?.GetValue("IPAddress") is string[] list
            && list.Any(s => IPAddress.TryParse(s, out var a) && a.Equals(address));
    }

    private static void Fill(ref MibUnicastIpAddressRow row, ulong luid, IPAddress address)
    {
        row.Family = AfInet;
        row.Ipv4Address = BitConverter.ToUInt32(address.GetAddressBytes());
        row.InterfaceLuid = luid;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);
    [LibraryImport("iphlpapi.dll")]
    private static partial void InitializeUnicastIpAddressEntry(out MibUnicastIpAddressRow row);
    [LibraryImport("iphlpapi.dll")]
    private static partial int CreateUnicastIpAddressEntry(in MibUnicastIpAddressRow row);
    [LibraryImport("iphlpapi.dll")]
    private static partial int GetUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);
    [LibraryImport("iphlpapi.dll")]
    private static partial int DeleteUnicastIpAddressEntry(in MibUnicastIpAddressRow row);
}
