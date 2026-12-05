using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace HomeRms.Controller.Mac.Models;

/// <summary>A saved agent endpoint the controller can monitor and connect to.</summary>
public sealed class MachineProfile : INotifyPropertyChanged
{
    private string _name = "";
    private string _host = "";
    private int _port = 7443;
    private bool _isOnline;
    private bool _isConnected;
    private string _statusLabel = "Unknown";
    private string _userAndOs = "";

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayTitle)); OnPropertyChanged(nameof(Initials)); }
    }

    public string Host
    {
        get => _host;
        set { _host = value; OnPropertyChanged(); OnPropertyChanged(nameof(Address)); OnPropertyChanged(nameof(Subtitle)); }
    }

    public int Port
    {
        get => _port;
        set { _port = value; OnPropertyChanged(); OnPropertyChanged(nameof(Address)); OnPropertyChanged(nameof(Subtitle)); }
    }

    [JsonIgnore]
    public string Address => $"{Host}:{Port}";

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Name) ? Host : Name;

    /// <summary>Two letters for the tile placeholder ("Office PC" → "OP").</summary>
    [JsonIgnore]
    public string Initials
    {
        get
        {
            var words = DisplayTitle.Split([' ', '-', '_', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return "?";
            if (words.Length == 1) return words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant();
            return string.Concat(char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0]));
        }
    }

    private IImage? _thumbnail;

    /// <summary>Small copy of the last frame seen in this session (memory only, never saved to disk).</summary>
    [JsonIgnore]
    public IImage? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasThumbnail)); }
    }

    [JsonIgnore]
    public bool HasThumbnail => _thumbnail is not null;

    [JsonIgnore]
    public string Subtitle => string.IsNullOrWhiteSpace(_userAndOs) ? Address : $"{Address} • {_userAndOs}";

    [JsonIgnore]
    public string UserAndOs
    {
        get => _userAndOs;
        set { _userAndOs = value; OnPropertyChanged(); OnPropertyChanged(nameof(Subtitle)); }
    }

    [JsonIgnore]
    public bool IsOnline
    {
        get => _isOnline;
        set { _isOnline = value; OnPropertyChanged(); OnPropertyChanged(nameof(DotBrush)); OnPropertyChanged(nameof(BadgeBackground)); }
    }

    [JsonIgnore]
    public bool IsConnected
    {
        get => _isConnected;
        set { _isConnected = value; OnPropertyChanged(); OnPropertyChanged(nameof(DotBrush)); OnPropertyChanged(nameof(BadgeBackground)); }
    }

    [JsonIgnore]
    public string StatusLabel
    {
        get => _statusLabel;
        set { _statusLabel = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public IBrush DotBrush => IsConnected
        ? new SolidColorBrush(Color.FromRgb(45, 212, 191))    // teal: active session
        : IsOnline
            ? new SolidColorBrush(Color.FromRgb(56, 189, 248))  // sky: reachable
            : new SolidColorBrush(Color.FromRgb(110, 119, 148)); // muted: offline / unknown

    [JsonIgnore]
    public IBrush BadgeBackground => IsConnected
        ? new SolidColorBrush(Color.FromArgb(220, 8, 40, 44))
        : IsOnline
            ? new SolidColorBrush(Color.FromArgb(220, 10, 30, 52))
            : new SolidColorBrush(Color.FromArgb(220, 20, 26, 46));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed record AppItem(string Name, string Version, string Publisher);

public sealed record ProcItem(int Pid, string Name, long MemoryMb)
{
    public string MemoryLabel => $"{MemoryMb} MB";
}
