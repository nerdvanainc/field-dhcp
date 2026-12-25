using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SimpleDhcp.Platform;

/// <summary>
/// ProgramData에는 일반 사용자도 폴더를 만들 수 있다. 미리 만들어 둔 폴더로 관리자 프로세스를 속이지 못하게
/// 소유자와 권한을 다시 정한다.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsDirectoryGuard
{
    public static DirectorySecurity CreateSecurity()
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (sid, rights) in new[]
        {
            (admins, FileSystemRights.FullControl),
            (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
            (new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute),
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        return security;
    }

    public static bool IsTrustedOwner(string owner)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return IsTrustedOwner(owner, identity.Owner?.Value);
    }

    /// <param name="current">지금 만드는 파일의 소유자. 권한을 올린 프로세스는 Administrators다.</param>
    public static bool IsTrustedOwner(string owner, string? current)
        => owner == current
           || owner == new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value
           || owner == new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;

    public static void Prepare(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Restore directory is a link");
        if (!info.Exists) info.Create(CreateSecurity());
        info.SetAccessControl(CreateSecurity());
    }
}
