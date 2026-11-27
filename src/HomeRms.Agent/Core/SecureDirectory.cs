using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HomeRms.Agent.Core;

/// <summary>
/// Admin-only folders for anything an elevated (or SYSTEM) agent writes and later executes or trusts.
/// Files staged in a user-writable folder (e.g. %LOCALAPPDATA%) can be swapped by unprivileged code
/// between "written" and "run elevated" — a local privilege escalation.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecureDirectory
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// %ProgramData%\HomeRMS-Secure — a direct child of %ProgramData% (whose ACL does not let users
    /// delete or rename other users' folders), unlike %ProgramData%\HomeRMS, which an unelevated
    /// agent may have created and therefore owns.
    /// </summary>
    public static string AdminOnlyRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HomeRMS-Secure");

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsSystem()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem;
    }

    /// <summary>Returns an admin-only subfolder of <see cref="AdminOnlyRoot"/> (created / re-secured as needed).</summary>
    public static string GetAdminOnlySubdirectory(string name)
    {
        EnsureAdminOnly(AdminOnlyRoot);
        var dir = Path.Combine(AdminOnlyRoot, name);
        EnsureAdminOnly(dir);
        return dir;
    }

    /// <summary>
    /// Creates <paramref name="path"/> (or re-applies the ACL) so only SYSTEM and Administrators have
    /// access, owned by Administrators, with inheritance from the parent cut. Throws when the folder is a
    /// link or its ACL cannot be made admin-only (e.g. a non-admin pre-created it and locked us out).
    /// </summary>
    public static void EnsureAdminOnly(string path)
    {
        var di = new DirectoryInfo(path);
        if (!di.Exists)
            di.Create(BuildAcl(withOwner: false));
        di.Refresh();
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException($"'{path}' is a link/junction; refusing to use it as an admin-only folder.");

        try { di.SetAccessControl(BuildAcl(withOwner: true)); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or PrivilegeNotHeldException)
        {
            di.SetAccessControl(BuildAcl(withOwner: false)); // owner change may be refused; the DACL is what matters
        }

        if (!IsAdminOnly(di))
            throw new UnauthorizedAccessException($"'{path}' could not be restricted to administrators.");
    }

    public static bool IsAdminOnly(DirectoryInfo di)
    {
        var sec = di.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !(owner.Equals(SystemSid) || owner.Equals(AdminsSid) || IsCurrentUser(owner)))
            return false;
        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (!(sid.Equals(SystemSid) || sid.Equals(AdminsSid))) return false;
        }
        return true;
    }

    private static bool IsCurrentUser(SecurityIdentifier sid)
    {
        // An elevated admin creating the folder may end up as its owner: fine, it is an administrator.
        using var id = WindowsIdentity.GetCurrent();
        return id.User is not null && sid.Equals(id.User) && IsElevated();
    }

    private static DirectorySecurity BuildAcl(bool withOwner)
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(AdminsSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (withOwner) sec.SetOwner(AdminsSid);
        return sec;
    }
}
