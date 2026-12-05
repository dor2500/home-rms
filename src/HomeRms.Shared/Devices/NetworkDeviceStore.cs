using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Security;

namespace HomeRms.Shared.Devices;

/// <summary>
/// A saved network device with a web admin page (devices.json). The device's own login is never stored here: the
/// embedded browser keeps its cookies and saved passwords in its own per-user profile. Secrets that quick actions
/// need (an API token: Home Assistant access token, Pi-hole app password, Proxmox API token; an SSH password; secret
/// headers of custom commands) are stored protected (<see cref="UserSecretProtector"/>), never in plain text.
/// </summary>
public sealed class NetworkDeviceProfile : INotifyPropertyChanged
{
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("HomeRMS.Devices.HomeAssistant.v1");
    private static readonly byte[] SshEntropy = Encoding.UTF8.GetBytes("HomeRMS.Devices.Ssh.v1");

    private string _name = "";
    private string _url = "";
    private DeviceCategory _category;
    private string _brand = "";
    private string _product = "";
    private string _model = "";
    private string _mac = "";
    private string _vendor = "";
    private bool _isGateway;
    private bool _isFavorite;
    private DateTime? _lastOpenedUtc;
    private List<PinnedCertificate> _pins = [];
    private string _protectedToken = "";
    private bool _isOnline;
    private bool _onlineKnown;
    private bool _isOpen;
    private string _printerUri = "";
    private List<CustomQuickCommand> _quickCommands = [];
    private string _switchId = "";
    private string _sshUser = "";
    private int _sshPort = 22;
    private string _sshKeyPath = "";
    private string _protectedSshPassword = "";
    private string _sshHostKey = "";
    private string _printerAlertState = "";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get => _name; set { _name = value?.Trim() ?? ""; Changed(); Changed(nameof(DisplayTitle)); } }

    /// <summary>The admin page ("https://192.168.1.10:5001/").</summary>
    public string Url
    {
        get => _url;
        set { _url = NormalizeUrl(value) ?? value?.Trim() ?? ""; Changed(); Changed(nameof(Host)); Changed(nameof(Subtitle)); Changed(nameof(DisplayTitle)); }
    }

    public DeviceCategory Category { get => _category; set { _category = value; Changed(); Changed(nameof(CategoryName)); Changed(nameof(IsHomeAssistant)); } }
    public string Brand { get => _brand; set { _brand = value ?? ""; Changed(); Changed(nameof(MakerLine)); } }
    /// <summary>The software / product line ("Synology DSM", "Home Assistant", "Pi-hole").</summary>
    public string Product { get => _product; set { _product = value ?? ""; Changed(); Changed(nameof(MakerLine)); Changed(nameof(IsHomeAssistant)); } }
    public string Model { get => _model; set { _model = value ?? ""; Changed(); Changed(nameof(MakerLine)); } }
    public string Mac { get => _mac; set { _mac = value ?? ""; Changed(); Changed(nameof(CanWake)); } }
    public string Vendor { get => _vendor; set { _vendor = value ?? ""; Changed(); } }
    public bool IsGateway { get => _isGateway; set { _isGateway = value; Changed(); } }
    public bool IsFavorite { get => _isFavorite; set { _isFavorite = value; Changed(); } }
    public DateTime? LastOpenedUtc { get => _lastOpenedUtc; set { _lastOpenedUtc = value; Changed(); } }

    /// <summary>Certificates the user trusted for this device (trust on first use).</summary>
    public List<PinnedCertificate> PinnedCertificates { get => _pins; set { _pins = value ?? []; Changed(); Changed(nameof(HasPinnedCertificate)); } }

    /// <summary>
    /// The device's API token as stored (DPAPI-protected on Windows), never the plain value: a Home Assistant access
    /// token, a Pi-hole app password (v6) or API token (v5), or a Proxmox API token (user@realm!id=secret).
    /// </summary>
    public string ProtectedToken { get => _protectedToken; set { _protectedToken = value ?? ""; Changed(); Changed(nameof(HasToken)); } }

    /// <summary>Printers: the IPP address that answered ("ipp://192.168.1.40:631/ipp/print"), found on first use.</summary>
    public string PrinterUri { get => _printerUri; set { _printerUri = value ?? ""; Changed(); } }

    /// <summary>The device's custom quick commands (HTTP requests or SSH commands).</summary>
    public List<CustomQuickCommand> QuickCommands { get => _quickCommands; set { _quickCommands = value ?? []; Changed(); } }

    /// <summary>Which relay / switch the quick actions toggle: Shelly channel ("0"), Tasmota relay ("1"), ESPHome switch id ("relay").</summary>
    public string SwitchId { get => _switchId; set { _switchId = value?.Trim() ?? ""; Changed(); } }

    /// <summary>SSH sign-in for custom SSH commands (user, port, private key file; the password is stored protected).</summary>
    public string SshUser { get => _sshUser; set { _sshUser = value?.Trim() ?? ""; Changed(); } }
    public int SshPort { get => _sshPort; set { _sshPort = value is > 0 and < 65536 ? value : 22; Changed(); } }
    public string SshKeyPath { get => _sshKeyPath; set { _sshKeyPath = value?.Trim() ?? ""; Changed(); } }
    public string ProtectedSshPassword { get => _protectedSshPassword; set { _protectedSshPassword = value ?? ""; Changed(); } }
    /// <summary>The SSH host key pinned on the first connection ("SHA256:…"); a different key is refused.</summary>
    public string SshHostKey { get => _sshHostKey; set { _sshHostKey = value ?? ""; Changed(); } }

    /// <summary>Printers: the alert conditions already reported (so a low-ink alert is raised once, not every check).</summary>
    public string PrinterAlertState { get => _printerAlertState; set { _printerAlertState = value ?? ""; } }

    [JsonIgnore] public bool IsOnline { get => _isOnline; set { _isOnline = value; _onlineKnown = true; Changed(); Changed(nameof(StatusLabel)); Changed(nameof(OnlineKnown)); } }
    [JsonIgnore] public bool OnlineKnown => _onlineKnown;
    /// <summary>Open in the device session tab.</summary>
    [JsonIgnore] public bool IsOpen { get => _isOpen; set { _isOpen = value; Changed(); } }
    [JsonIgnore] public string Host => Uri.TryCreate(_url, UriKind.Absolute, out var u) ? u.Host.Trim('[', ']') : _url;
    [JsonIgnore] public string DisplayTitle => _name.Length > 0 ? _name : Host;
    [JsonIgnore] public string CategoryName => DeviceCategories.DisplayName(_category);
    [JsonIgnore] public bool CanWake => _mac.Length > 0;
    [JsonIgnore] public bool HasToken => _protectedToken.Length > 0;
    [JsonIgnore] public bool HasPinnedCertificate => _pins.Count > 0;
    [JsonIgnore] public bool IsHomeAssistant => string.Equals(_product, "Home Assistant", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsPrinter => _category == DeviceCategory.Printer;
    [JsonIgnore] public bool IsPiHole => Is("Pi-hole");
    [JsonIgnore] public bool IsProxmox => Is("Proxmox VE") || Is("Proxmox");
    [JsonIgnore] public bool IsShelly => Is("Shelly");
    [JsonIgnore] public bool IsTasmota => Is("Tasmota");
    [JsonIgnore] public bool IsEspHome => Is("ESPHome");
    /// <summary>ESPHome switch id to use: the saved one, else "relay".</summary>
    [JsonIgnore] public string EffectiveSwitchId => _switchId.Length > 0 ? _switchId : "relay";
    [JsonIgnore] public bool HasSshPassword => _protectedSshPassword.Length > 0;

    private bool Is(string product) => string.Equals(_product, product, StringComparison.OrdinalIgnoreCase) || string.Equals(_brand, product, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Synology DS220+" / "TP-Link Archer AX55" / the category.</summary>
    [JsonIgnore]
    public string MakerLine
    {
        get
        {
            var brand = _brand.Length > 0 ? _brand : _vendor;
            var detail = _model.Length > 0 ? _model : _product;
            if (detail.Length > 0 && brand.Length > 0 && detail.StartsWith(brand, StringComparison.OrdinalIgnoreCase)) return detail;
            var line = string.Join(' ', new[] { brand, detail }.Where(s => s.Length > 0));
            return line.Length > 0 ? line : CategoryName;
        }
    }

    /// <summary>"192.168.1.10 · :5001" style address line (shown left to right).</summary>
    [JsonIgnore]
    public string Subtitle => Uri.TryCreate(_url, UriKind.Absolute, out var u)
        ? u.IsDefaultPort ? $"{u.Scheme}://{u.Host}" : $"{u.Scheme}://{u.Host}:{u.Port}"
        : _url;

    [JsonIgnore]
    public string StatusLabel => !_onlineKnown ? L.T("Not checked") : _isOnline ? L.T("Online") : L.T("Offline");

    public string? GetToken() => UserSecretProtector.Unprotect(_protectedToken, TokenEntropy);
    public void SetToken(string? token) => ProtectedToken = UserSecretProtector.Protect(token, TokenEntropy);
    public string? GetSshPassword() => UserSecretProtector.Unprotect(_protectedSshPassword, SshEntropy);
    public void SetSshPassword(string? password) => ProtectedSshPassword = UserSecretProtector.Protect(password, SshEntropy);

    /// <summary>"192.168.1.1" → "http://192.168.1.1/", "nas:5001" → "https://nas:5001/"; null when not an http(s) address.</summary>
    public static string? NormalizeUrl(string? text)
    {
        if (!NetworkDeviceDiscovery.TryParseAddress(text, out var host, out var port, out var https)) return null;
        var t = text!.Trim();
        if (t.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(t, UriKind.Absolute, out var full))
            return full.GetLeftPart(UriPartial.Path) + full.Query;
        return port > 0 ? WebPorts.BuildUrl(host, port, https) : WebPorts.BuildUrl(host, 80, false);
    }

    public void RefreshLocalized() => Changed(string.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>A profile filled from a discovery result.</summary>
    public static NetworkDeviceProfile FromDiscovery(DiscoveredDevice d) => new()
    {
        Name = d.Classification.Name ?? "",
        Url = d.Url ?? WebPorts.BuildUrl(d.Host, 80, false),
        Category = d.Category,
        Brand = d.Classification.Brand ?? "",
        Product = d.Classification.Product ?? "",
        Model = d.Classification.Model ?? "",
        Mac = d.Evidence.Mac ?? "",
        Vendor = d.Evidence.Vendor ?? "",
        IsGateway = d.IsGateway,
    };
}

/// <summary>Saved network devices in devices.json next to machines.json and tvs.json (%AppData%\HomeRMS, ~/.config/HomeRMS).</summary>
public sealed class NetworkDeviceStore(string filePath)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeRMS", "devices.json");

    public string FilePath { get; } = filePath;

    /// <summary>Screenshot runs: never write sample devices to disk.</summary>
    public bool ReadOnly { get; set; }

    public List<NetworkDeviceProfile> Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<List<NetworkDeviceProfile>>(File.ReadAllText(FilePath), Options) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            AtomicFile.PreserveCorrupt(FilePath);
        }
        return [];
    }

    public void Save(IEnumerable<NetworkDeviceProfile> devices)
    {
        if (ReadOnly) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        if (!OperatingSystem.IsWindows()) AtomicFile.EnsurePrivateDirectory(dir);
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(devices.ToList(), Options), privateOnly: true);
    }
}
