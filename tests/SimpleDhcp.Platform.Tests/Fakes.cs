global using System.Net;
global using SimpleDhcp.Core;

namespace SimpleDhcp.Platform.Tests;

/// <summary>명령을 실행하지 않고 기록만 한다.</summary>
internal sealed class FakeRunner : ICommandRunner
{
    public List<string> Calls { get; } = [];
    public Func<string, IReadOnlyList<string>, CommandResult?> Respond { get; set; } = (_, _) => null;

    public Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, CancellationToken cancel)
    {
        Calls.Add(file + " " + string.Join(' ', args));
        return Task.FromResult(Respond(file, args) ?? new CommandResult(0, "", ""));
    }
}

internal static class Sample
{
    public const string WinId = "{11111111-2222-3333-4444-555555555555}";
    public const string Uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    public static readonly MacAddress Mac = new(0x020000000001);
    public static readonly IPAddress Server = IPAddress.Parse("192.168.100.1");

    public static AdapterInfo Adapter(string id = WinId, bool up = true, IPAddress? address = null, int index = 7)
        => new(id, id, "test adapter", index, Mac, up, true, false, false,
            address is null ? AddressOrigin.None : AddressOrigin.Static, address, address is null ? 0 : 24);

    public static SavedAddress Saved(AddressMethod method, string id, string? previous = null, params string[] addresses)
        => new(id, id, method, addresses.Select(a => new AddedAddress(IPAddress.Parse(a), 24)).ToArray(), previous);
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("sdhcp-test-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() => Directory.Delete(Path, true);
}
