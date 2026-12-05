using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomeRms.Shared.Localization;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Protects TV secrets at rest. A client key, token, certificate or pre-shared key lets anyone holding it control
/// the TV, so it is never stored in plain text: on Windows it is encrypted with DPAPI for the current user
/// (like the endpoint passwords in machines.json); elsewhere it is kept only in an owner-only (0600) file.
/// </summary>
public static class TvSecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const string LocalPrefix = "local:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HomeRMS.SmartTV.v1");

    /// <summary>True when secrets are encrypted (Windows DPAPI) rather than only file-permission protected.</summary>
    public static bool Encrypts => OperatingSystem.IsWindows();

    public static string Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (OperatingSystem.IsWindows())
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        return LocalPrefix + Convert.ToBase64String(bytes);
    }

    /// <summary>The secret, or null when it is missing or cannot be decrypted (another user / another PC).</summary>
    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows()) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]), Entropy, DataProtectionScope.CurrentUser));
            }
            if (stored.StartsWith(LocalPrefix, StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored[LocalPrefix.Length..]));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        return null;
    }
}

/// <summary>A saved TV (tvs.json). The secret is stored protected; see <see cref="TvSecretProtector"/>.</summary>
public sealed class TvProfile : INotifyPropertyChanged
{
    private string _name = "";
    private string _host = "";
    private TvBrand _brand;
    private string _model = "";
    private string _mac = "";
    private string _wifiMac = "";
    private string _protectedSecret = "";
    private DateTime? _lastConnectedUtc;
    private bool _isFavorite;
    private bool _isConnected;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get => _name; set { _name = value ?? ""; Changed(); Changed(nameof(DisplayTitle)); } }
    public string Host { get => _host; set { _host = value?.Trim() ?? ""; Changed(); Changed(nameof(DisplayTitle)); Changed(nameof(Subtitle)); } }
    public TvBrand Brand { get => _brand; set { _brand = value; Changed(); Changed(nameof(BrandName)); Changed(nameof(BrandShort)); Changed(nameof(BrandId)); } }
    public string Model { get => _model; set { _model = value ?? ""; Changed(); Changed(nameof(Subtitle)); } }
    /// <summary>Wired MAC address, learned on connect (Wake-on-LAN).</summary>
    public string Mac { get => _mac; set { _mac = value ?? ""; Changed(); Changed(nameof(CanWake)); } }
    public string WifiMac { get => _wifiMac; set { _wifiMac = value ?? ""; Changed(); Changed(nameof(CanWake)); } }
    /// <summary>The pairing secret as stored (DPAPI-protected on Windows). Never the plain value.</summary>
    public string ProtectedSecret { get => _protectedSecret; set { _protectedSecret = value ?? ""; Changed(); Changed(nameof(IsPaired)); } }
    public DateTime? LastConnectedUtc { get => _lastConnectedUtc; set { _lastConnectedUtc = value; Changed(); Changed(nameof(StatusLabel)); } }
    public bool IsFavorite { get => _isFavorite; set { _isFavorite = value; Changed(); } }

    [JsonIgnore] public bool IsConnected { get => _isConnected; set { _isConnected = value; Changed(); Changed(nameof(StatusLabel)); } }
    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(_name) ? _host : _name;
    [JsonIgnore] public string BrandName => TvBrands.DisplayName(_brand);
    [JsonIgnore] public string BrandShort => TvBrands.ShortName(_brand);
    [JsonIgnore] public string BrandId => TvBrands.Id(_brand);
    [JsonIgnore] public string Subtitle => string.IsNullOrWhiteSpace(_model) ? _host : $"{_host} · {_model}";
    [JsonIgnore] public bool IsPaired => _protectedSecret.Length > 0 || _brand == TvBrand.Roku;
    [JsonIgnore] public bool CanWake => _mac.Length > 0 || _wifiMac.Length > 0;

    [JsonIgnore]
    public string StatusLabel => _isConnected ? L.T("Connected")
        : _lastConnectedUtc is { } t ? L.T("Last used {0:d}", t.ToLocalTime())
        : L.T("Not connected yet");

    public string? GetSecret() => TvSecretProtector.Unprotect(_protectedSecret);
    public void SetSecret(string? secret) => ProtectedSecret = TvSecretProtector.Protect(secret);

    public void RefreshLocalized() => Changed(string.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Saved TVs in tvs.json next to machines.json (%AppData%\HomeRMS, ~/.config/HomeRMS).</summary>
public sealed class TvStore(string filePath)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeRMS", "tvs.json");

    public string FilePath { get; } = filePath;

    /// <summary>Screenshot runs: never write sample TVs to disk.</summary>
    public bool ReadOnly { get; set; }

    public List<TvProfile> Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<List<TvProfile>>(File.ReadAllText(FilePath), Options) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            AtomicFile.PreserveCorrupt(FilePath);
        }
        return [];
    }

    public void Save(IEnumerable<TvProfile> tvs)
    {
        if (ReadOnly) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        if (!OperatingSystem.IsWindows()) AtomicFile.EnsurePrivateDirectory(dir);
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(tvs.ToList(), Options), privateOnly: true);
    }
}
