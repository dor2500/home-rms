using HomeRms.Shared.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HomeRms.Controller.Views;

/// <summary>
/// The full-screen connection bar (like mstsc's): slides in when the pointer touches the top edge of the
/// screen, hides again ~2 s after the pointer leaves it unless pinned. Raises events; MainWindow does the work.
/// </summary>
public partial class ConnectionBar : UserControl
{
    public static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _hideTimer;
    private bool _shown = true;
    private bool _suppressPinEvent;

    public event Action<bool>? PinChanged;
    public event Action<FrameworkElement>? KeysRequested;
    public event Action<FrameworkElement>? DisplayRequested;
    public event Action? MinimizeRequested;
    public event Action? RestoreRequested;
    public event Action? DisconnectRequested;

    public ConnectionBar()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer { Interval = HideDelay };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!IsPinned && !IsMouseOver && !MenuOpen) Hide();
        };
        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) => ScheduleHide();
    }

    public bool IsPinned => PinButton.IsChecked == true;

    /// <summary>True while a menu opened from the bar is showing (the bar stays visible).</summary>
    public bool MenuOpen { get; set; }

    public void SetPinned(bool pinned)
    {
        _suppressPinEvent = true;
        PinButton.IsChecked = pinned;
        _suppressPinEvent = false;
        PinButton.ToolTip = pinned ? L.T("Unpin the connection bar (auto-hide)") : L.T("Pin the connection bar");
    }

    public void SetTitle(string title) => TitleText.Text = title;

    public void SetScaleLabel(string label) => ScaleText.Text = label;

    /// <param name="quality">0 = unknown, 1 = good, 2 = fair, 3 = poor.</param>
    public void SetStatus(string status, int quality)
    {
        StatusText.Text = status;
        QualityDot.Fill = quality switch
        {
            1 => new SolidColorBrush(Color.FromRgb(0xC6, 0xF4, 0x32)),
            2 => new SolidColorBrush(Color.FromRgb(0xF4, 0xC4, 0x32)),
            3 => new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x5E)),
            _ => new SolidColorBrush(Color.FromRgb(0xA3, 0xA3, 0x9A)),
        };
        QualityDot.ToolTip = quality switch { 1 => L.T("Connection: good"), 2 => L.T("Connection: fair"), 3 => L.T("Connection: poor"), _ => null };
    }

    /// <summary>Slides the bar in and (unless pinned) schedules hiding it again.</summary>
    public void Reveal()
    {
        Visibility = Visibility.Visible;
        if (!_shown)
        {
            _shown = true;
            Animate(0);
        }
        ScheduleHide();
    }

    public void ScheduleHide()
    {
        _hideTimer.Stop();
        if (!IsPinned) _hideTimer.Start();
    }

    public void Hide()
    {
        _hideTimer.Stop();
        if (!_shown) return;
        _shown = false;
        Animate(-(ActualHeight > 0 ? ActualHeight : 40) + 3); // a 3 px lip stays visible as a hint
    }

    private void Animate(double to)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(to < 0 ? 180 : 140))
        {
            EasingFunction = new CubicEase { EasingMode = to < 0 ? EasingMode.EaseIn : EasingMode.EaseOut },
        };
        Slide.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private void OnPinChanged(object sender, RoutedEventArgs e)
    {
        PinButton.ToolTip = IsPinned ? L.T("Unpin the connection bar (auto-hide)") : L.T("Pin the connection bar");
        if (_suppressPinEvent) return;
        if (IsPinned) _hideTimer.Stop();
        else ScheduleHide();
        PinChanged?.Invoke(IsPinned);
    }

    private void OnKeysClick(object sender, RoutedEventArgs e) => KeysRequested?.Invoke(KeysButton);
    private void OnDisplayClick(object sender, RoutedEventArgs e) => DisplayRequested?.Invoke(DisplayButton);
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke();
    private void OnRestoreClick(object sender, RoutedEventArgs e) => RestoreRequested?.Invoke();
    private void OnDisconnectClick(object sender, RoutedEventArgs e) => DisconnectRequested?.Invoke();
}
