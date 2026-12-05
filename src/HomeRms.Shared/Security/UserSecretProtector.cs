using System.Security.Cryptography;
using System.Text;

namespace HomeRms.Shared.Security;

/// <summary>
/// Protects small secrets at rest for the current user (TV pairing keys, Home Assistant access tokens). On Windows
/// they are encrypted with DPAPI (CurrentUser scope) plus a per-purpose entropy, so a value copied from one store
/// cannot be decrypted as another; elsewhere they are only kept in owner-only (0600) files. Stored values carry a
/// prefix ("dpapi:" / "local:") so the format can change later.
/// </summary>
public static class UserSecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const string LocalPrefix = "local:";

    /// <summary>True when secrets are encrypted (Windows DPAPI) rather than only file-permission protected.</summary>
    public static bool Encrypts => OperatingSystem.IsWindows();

    public static string Protect(string? secret, byte[] entropy)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (OperatingSystem.IsWindows())
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser));
        return LocalPrefix + Convert.ToBase64String(bytes);
    }

    /// <summary>The secret, or null when it is missing or cannot be decrypted (another user, another PC, another purpose).</summary>
    public static string? Unprotect(string? stored, byte[] entropy)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows()) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]), entropy, DataProtectionScope.CurrentUser));
            }
            if (stored.StartsWith(LocalPrefix, StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored[LocalPrefix.Length..]));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        return null;
    }
}
