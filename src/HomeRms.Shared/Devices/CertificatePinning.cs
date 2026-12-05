using System.Security.Cryptography;
using System.Text;

namespace HomeRms.Shared.Devices;

/// <summary>Why the browser rejected a server certificate (mapped from WebView2's error status).</summary>
public enum CertificateProblem
{
    None,
    /// <summary>Self-signed or issued by an unknown authority: the usual case for a router or NAS.</summary>
    UntrustedIssuer,
    /// <summary>The certificate names another host (devices opened by IP address).</summary>
    NameMismatch,
    Expired,
    /// <summary>Revoked by its issuer: never accepted.</summary>
    Revoked,
    /// <summary>Malformed, weak or otherwise invalid: never accepted.</summary>
    Invalid,
}

/// <summary>What to do with a certificate error.</summary>
public enum PinDecision
{
    /// <summary>The certificate is exactly the one the user trusted for this device: continue.</summary>
    AllowPinned,
    /// <summary>First visit with this certificate: stop and ask (show the fingerprint).</summary>
    AskFirstUse,
    /// <summary>A certificate was trusted for this device before, and this one is different: stop and warn.</summary>
    WarnChanged,
    /// <summary>Never accepted (revoked / invalid): the browser's own error stands.</summary>
    Block,
    /// <summary>The request is not to the device itself (another host or port): normal browser validation applies.</summary>
    NotThisDevice,
}

/// <summary>One certificate the user trusted for one device origin (host:port), by SHA-256 of the DER bytes.</summary>
public sealed record PinnedCertificate(string Origin, string Sha256, string? Subject = null, DateTime? PinnedUtc = null, DateTime? ExpiresUtc = null);

/// <summary>
/// Trust-on-first-use pinning for LAN devices with self-signed certificates. Only the exact certificate the user
/// approved is accepted, only for the device's own origin (scheme host:port), and only for problems a self-signed
/// certificate explains (unknown issuer, name mismatch, expiry). TLS validation is never turned off: every other
/// host, and every other certificate for this one, gets the browser's normal checks.
/// </summary>
public static class CertificatePinning
{
    /// <summary>"https://192.168.1.10:5001/x" → "192.168.1.10:5001" (lower case, default port explicit); null for non-https.</summary>
    public static string? OriginOf(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps ? $"{uri.IdnHost.Trim('[', ']').ToLowerInvariant()}:{uri.Port}" : null;

    public static PinDecision Decide(Uri deviceUrl, Uri requestUri, CertificateProblem problem, string presentedSha256, IEnumerable<PinnedCertificate> pins)
    {
        var deviceHost = deviceUrl.IdnHost.Trim('[', ']');
        var requestOrigin = OriginOf(requestUri);
        // The device's own host on any https port (a NAS redirects :5000 → :5001), never another host
        if (requestOrigin is null || !string.Equals(requestUri.IdnHost.Trim('[', ']'), deviceHost, StringComparison.OrdinalIgnoreCase))
            return PinDecision.NotThisDevice;
        if (problem is CertificateProblem.Revoked or CertificateProblem.Invalid or CertificateProblem.None) return PinDecision.Block;

        var pinned = pins.Where(p => string.Equals(p.Origin, requestOrigin, StringComparison.OrdinalIgnoreCase)).ToList();
        if (pinned.Count == 0) return PinDecision.AskFirstUse;
        return pinned.Any(p => FingerprintsEqual(p.Sha256, presentedSha256)) ? PinDecision.AllowPinned : PinDecision.WarnChanged;
    }

    public static bool FingerprintsEqual(string a, string b)
    {
        var x = Normalize(a);
        var y = Normalize(b);
        return x.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(x), Encoding.ASCII.GetBytes(y));
    }

    private static string Normalize(string s) => new string(s.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    /// <summary>SHA-256 of the DER certificate, as 64 upper-case hex digits.</summary>
    public static string Sha256(byte[] der) => Convert.ToHexString(SHA256.HashData(der));

    /// <summary>SHA-256 of a PEM certificate (the first CERTIFICATE block); null when the PEM is not one.</summary>
    public static string? Sha256FromPem(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem)) return null;
        const string begin = "-----BEGIN CERTIFICATE-----", end = "-----END CERTIFICATE-----";
        var a = pem.IndexOf(begin, StringComparison.Ordinal);
        var b = a < 0 ? -1 : pem.IndexOf(end, a, StringComparison.Ordinal);
        if (a < 0 || b < 0) return null;
        try { return Sha256(Convert.FromBase64String(pem[(a + begin.Length)..b].Trim())); }
        catch (FormatException) { return null; }
    }

    /// <summary>"AB:CD:…" in groups, for display (the full 32 bytes).</summary>
    public static string Display(string sha256)
    {
        var hex = Normalize(sha256);
        return string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>Adds (or replaces) the pin for an origin; returns the new list.</summary>
    public static List<PinnedCertificate> Pin(IEnumerable<PinnedCertificate> pins, string origin, string sha256, string? subject, DateTime? expiresUtc, DateTime nowUtc) =>
    [
        .. pins.Where(p => !string.Equals(p.Origin, origin, StringComparison.OrdinalIgnoreCase)),
        new PinnedCertificate(origin.ToLowerInvariant(), Normalize(sha256), subject, nowUtc, expiresUtc),
    ];
}
