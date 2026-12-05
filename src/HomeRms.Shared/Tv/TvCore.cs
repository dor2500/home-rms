using System.Text.Json.Serialization;

namespace HomeRms.Shared.Tv;

/// <summary>The TV platforms Home RMS can control. The JSON names match the reference app (universal-tv-remote).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TvBrand>))]
public enum TvBrand
{
    [JsonStringEnumMemberName("webos")] WebOs,
    [JsonStringEnumMemberName("androidtv")] AndroidTv,
    [JsonStringEnumMemberName("samsung")] Samsung,
    [JsonStringEnumMemberName("roku")] Roku,
    [JsonStringEnumMemberName("sony")] Sony,
    [JsonStringEnumMemberName("vizio")] Vizio,
}

/// <summary>What a connected TV offers. The UI hides every control whose capability is missing.</summary>
[Flags]
public enum TvCapabilities
{
    None = 0,
    /// <summary>Installed apps can be listed and opened.</summary>
    Apps = 1 << 0,
    /// <summary>The app list is a fixed list of common apps (the protocol cannot list what is installed).</summary>
    AppsCommon = 1 << 1,
    Inputs = 1 << 2,
    Text = 1 << 3,
    TextDelete = 1 << 4,
    VolumeSet = 1 << 5,
    Mute = 1 << 6,
    ScreenOff = 1 << 7,
    PowerOff = 1 << 8,
    /// <summary>Relative mouse pointer (move, click, scroll).</summary>
    Pointer = 1 << 9,
    /// <summary>Screenshots of the TV picture.</summary>
    Capture = 1 << 10,
}

/// <summary>How the TV asks its owner to approve this app.</summary>
public enum TvPairingKind
{
    /// <summary>Accept the connection on the TV with its remote.</summary>
    Prompt,
    /// <summary>Type the PIN the TV shows (LG PIN pairing, Vizio).</summary>
    Pin,
    /// <summary>Type the 6-character code the TV shows (Android TV / Google TV).</summary>
    Code,
    /// <summary>Type the pre-shared key set in the TV's IP control settings (Sony BRAVIA).</summary>
    Psk,
}

public enum TvErrorCode
{
    Unreachable,
    PairingTimeout,
    PairingRejected,
    BadPin,
    NotPaired,
    NotConnected,
    Unsupported,
    BadInput,
    Timeout,
    RequestFailed,
    ControlDisabled,
    NoPermission,
    NoImage,
    CertBlacklisted,
    RegisterError,
    NotDetected,
}

/// <summary>A TV error with a stable code the UI turns into a translated message.</summary>
public sealed class TvException(TvErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public TvErrorCode Code { get; } = code;
}

public sealed record TvApp(string Id, string Title, string? IconUrl = null);

public sealed record TvInput(string Id, string Label);

public sealed record TvInfo(string? Model, string? Product, string? Mac, string? WifiMac);

/// <summary>Live state pushed by the TV (or polled); null members did not change.</summary>
public sealed record TvState(int? Volume = null, bool? Muted = null, string? AppId = null);

public sealed record TvImage(string Mime, byte[] Data);

/// <summary>Options for one connection attempt.</summary>
public sealed record TvConnectOptions
{
    /// <summary>LG only: pair with a PIN shown on the TV instead of an on-screen prompt.</summary>
    public bool PinPairing { get; init; }
}

/// <summary>Overrides for tests and fakes (ports, URLs, timeouts). Real TVs use the defaults.</summary>
public sealed record TvDriverOptions
{
    /// <summary>WebSocket base URLs tried in order (LG, Samsung).</summary>
    public IReadOnlyList<string>? Endpoints { get; init; }
    /// <summary>HTTP base URL (Roku, Sony) or Samsung's REST base.</summary>
    public string? BaseUrl { get; init; }
    /// <summary>Vizio HTTPS bases tried in order.</summary>
    public IReadOnlyList<string>? Bases { get; init; }
    public int? PairingPort { get; init; }
    public int? RemotePort { get; init; }
    public TimeSpan? PairingTimeout { get; init; }
    public TimeSpan? RequestTimeout { get; init; }
    public TimeSpan? PollInterval { get; init; }
}

/// <summary>Button names shared by every driver (the reference app's names).</summary>
public static class TvButtons
{
    public const string Up = "UP", Down = "DOWN", Left = "LEFT", Right = "RIGHT", Enter = "ENTER", Back = "BACK", Exit = "EXIT",
        Home = "HOME", Menu = "MENU", QuickMenu = "QMENU", Info = "INFO", Guide = "GUIDE", VolumeUp = "VOLUMEUP",
        VolumeDown = "VOLUMEDOWN", Mute = "MUTE", ChannelUp = "CHANNELUP", ChannelDown = "CHANNELDOWN", Play = "PLAY",
        Pause = "PAUSE", Stop = "STOP", Rewind = "REWIND", FastForward = "FASTFORWARD", Red = "RED", Green = "GREEN",
        Yellow = "YELLOW", Blue = "BLUE";

    public static readonly IReadOnlyList<string> Digits = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];

    /// <summary>Looks a button up in a driver's key map (case-insensitive); unknown names are refused.</summary>
    public static T Map<T>(IReadOnlyDictionary<string, T> map, string name)
    {
        if (map.TryGetValue(name.ToUpperInvariant(), out var value)) return value;
        throw new TvException(TvErrorCode.BadInput, $"Unknown button: {name}");
    }
}

/// <summary>Static facts about each platform (UI labels, ports, pairing).</summary>
public static class TvBrands
{
    public static readonly IReadOnlyList<TvBrand> All = [TvBrand.WebOs, TvBrand.AndroidTv, TvBrand.Samsung, TvBrand.Roku, TvBrand.Sony, TvBrand.Vizio];

    public static string DisplayName(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => "LG webOS",
        TvBrand.AndroidTv => "Android TV / Google TV",
        TvBrand.Samsung => "Samsung Tizen",
        TvBrand.Roku => "Roku",
        TvBrand.Sony => "Sony BRAVIA",
        TvBrand.Vizio => "Vizio SmartCast",
        _ => brand.ToString(),
    };

    /// <summary>Short maker name for tiles ("LG", "Samsung"…).</summary>
    public static string ShortName(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => "LG",
        TvBrand.AndroidTv => "Android TV",
        TvBrand.Samsung => "Samsung",
        TvBrand.Roku => "Roku",
        TvBrand.Sony => "Sony",
        TvBrand.Vizio => "Vizio",
        _ => brand.ToString(),
    };

    public static string Ports(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => "wss 3001 / ws 3000",
        TvBrand.AndroidTv => "TLS 6467 (pair) / 6466",
        TvBrand.Samsung => "wss 8002 / ws 8001",
        TvBrand.Roku => "HTTP 8060",
        TvBrand.Sony => "HTTP 80",
        TvBrand.Vizio => "HTTPS 7345 / 9000",
        _ => "",
    };

    /// <summary>The stable JSON / command-line id ("webos", "androidtv"…).</summary>
    public static string Id(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => "webos",
        TvBrand.AndroidTv => "androidtv",
        TvBrand.Samsung => "samsung",
        TvBrand.Roku => "roku",
        TvBrand.Sony => "sony",
        TvBrand.Vizio => "vizio",
        _ => brand.ToString().ToLowerInvariant(),
    };

    public static TvBrand? FromId(string? id) => All.Cast<TvBrand?>().FirstOrDefault(b => string.Equals(Id(b!.Value), id, StringComparison.OrdinalIgnoreCase));
}
