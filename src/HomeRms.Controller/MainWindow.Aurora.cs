using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HomeRms.Controller.Models;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

/// <summary>
/// "Aurora Glass" shell behaviour (v3.0): command palette in the header (Ctrl+K), dark / light theme
/// toggle, the slim rail that expands on hover, the collapsible Fleet operations / audit sections and
/// the hub relay chip.
/// </summary>
public partial class MainWindow
{
    /// <summary>One command palette row: a page or an endpoint.</summary>
    public sealed record PaletteItem(string Title, string Detail, string Kind, Geometry? Icon, Action Open);

    private DispatcherTimer? _railHoverTimer;
    private bool _railHoverExpanded;

    private void InitializeAurora()
    {
        UpdateHubRelayChip();
        UpdateThemeToggleIcon();
        Palette.ThemeChanged += UpdateThemeToggleIcon;
        HomeRms.Shared.Localization.L.LanguageChanged += UpdateHubRelayChip;
        Closed += (_, _) =>
        {
            Palette.ThemeChanged -= UpdateThemeToggleIcon;
            HomeRms.Shared.Localization.L.LanguageChanged -= UpdateHubRelayChip;
        };

        _railHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _railHoverTimer.Tick += (_, _) =>
        {
            _railHoverTimer.Stop();
            if (!_sidebarCollapsed || !RailBorder.IsMouseOver) return;
            _railHoverExpanded = true;
            SetRailVisual(expanded: true, animate: true);
        };
    }

    // ---------------- Hub relay chip ----------------
    private void UpdateHubRelayChip()
    {
        if (HubRelayStatusText is null || _centralHub is null) return;
        HubRelayStatusText.Text = _centralHub.IsRunning ? L.T("Hub relay :{0}", _centralHub.Port) : L.T("Hub standby");
        HubRelayStatusText.ToolTip = _centralHub.AuthRequired
            ? L.T("Mobile web app relay. Sign-in required: hub access key (Server & PKI) or 2FA code.")
            : L.T("Mobile web app relay. WARNING: sign-in is turned off (Server & PKI).");
        if (HubRelayDot is not null)
            HubRelayDot.Fill = (Brush)FindResource(_centralHub.IsRunning ? "OkBrush" : "WarnBrush");
    }

    // ---------------- Theme toggle ----------------
    private void UpdateThemeToggleIcon()
    {
        if (ThemeToggleIcon is null) return;
        // Show what a click switches to: the sun while dark, the moon while light.
        ThemeToggleIcon.Data = (Geometry)FindResource(ThemeManager.IsLight ? "GeoMoon" : "GeoSun");
        if (ThemeMenuSystem is not null)
        {
            ThemeMenuSystem.IsChecked = ThemeManager.CurrentTheme == ThemeManager.System;
            ThemeMenuDark.IsChecked = ThemeManager.CurrentTheme == ThemeManager.Dark;
            ThemeMenuLight.IsChecked = ThemeManager.CurrentTheme == ThemeManager.Light;
        }
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
        => SelectThemeFromShell(ThemeManager.IsLight ? ThemeManager.Dark : ThemeManager.Light);

    private void OnThemeMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string theme }) SelectThemeFromShell(theme);
    }

    /// <summary>Routes through ThemeCombo so the existing save + apply path (OnThemeComboChanged) runs.</summary>
    private void SelectThemeFromShell(string theme)
    {
        foreach (ComboBoxItem item in ThemeCombo.Items)
        {
            if (!string.Equals(item.Tag as string, theme, StringComparison.OrdinalIgnoreCase)) continue;
            if (ReferenceEquals(ThemeCombo.SelectedItem, item))
                ThemeManager.Apply(theme, this); // same preset (e.g. System) – re-apply anyway
            else
                ThemeCombo.SelectedItem = item;
            break;
        }
        UpdateThemeToggleIcon();
    }

    // ---------------- Rail: expands on hover while slim ----------------
    private void OnRailMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_sidebarCollapsed || _isFullScreen) return;
        _railHoverTimer?.Stop();
        _railHoverTimer?.Start();
    }

    private void OnRailMouseLeave(object sender, MouseEventArgs e)
    {
        _railHoverTimer?.Stop();
        if (!_railHoverExpanded) return;
        _railHoverExpanded = false;
        if (_sidebarCollapsed) SetRailVisual(expanded: false, animate: true);
    }

    // ---------------- Fleet page sections ----------------
    private void OnFleetOpsToggled(object sender, RoutedEventArgs e)
    {
        if (FleetPowerHost is null || FleetOpsToggle is null) return;
        var open = FleetOpsToggle.IsChecked == true;
        FleetPowerHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (FleetBroadcastPanel is not null)
            FleetBroadcastPanel.Visibility = open && FleetBroadcastToggle?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AnimateChevron(FleetOpsChevronRotate, open);
    }

    private void OnFleetBroadcastToggled(object sender, RoutedEventArgs e)
    {
        if (FleetBroadcastPanel is null || FleetBroadcastToggle is null) return;
        var show = FleetBroadcastToggle.IsChecked == true;
        if (show && FleetOpsToggle.IsChecked != true) FleetOpsToggle.IsChecked = true;
        FleetBroadcastPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) Dispatcher.BeginInvoke(() => MassCommandBox.Focus(), DispatcherPriority.Input);
    }

    private void OnFleetAuditToggled(object sender, RoutedEventArgs e)
    {
        if (FleetActivityList is null || FleetAuditToggle is null) return;
        var open = FleetAuditToggle.IsChecked == true;
        FleetActivityList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (FleetAuditChevron is not null)
            FleetAuditChevron.RenderTransform = new RotateTransform(open ? 0 : 180);
    }

    private static void AnimateChevron(RotateTransform? rotate, bool open)
    {
        if (rotate is null) return;
        var to = open ? 0 : -90;
        if (!SystemParameters.ClientAreaAnimation) { rotate.Angle = to; return; }
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    // ---------------- Command palette (Ctrl+K) ----------------
    private void FocusCommandPalette()
    {
        if (TopBarBorder.Visibility != Visibility.Visible) return;
        HeaderSearchBox.Focus();
        HeaderSearchBox.SelectAll();
        RefreshCommandPalette();
    }

    private IEnumerable<PaletteItem> PalettePages()
    {
        Geometry G(string key) => (Geometry)FindResource(key);
        PaletteItem Page(string title, string detail, string icon, ToggleButton nav) =>
            new(L.T(title), L.T(detail), L.T("Page"), G(icon), () => nav.IsChecked = true);

        yield return Page("Home", "Connect to a computer, recent sessions and favourites", "GeoHome", NavHome);
        yield return Page("Overview", "Relay metrics, fleet health and the audit trail of the central hub", "GeoOverview", NavOverview);
        yield return Page("Endpoints", "Endpoint tiles, power actions and PowerShell broadcast", "GeoFleet", NavFleet);
        yield return Page("Inventory & procs", "Hardware, installed applications and running processes of the connected endpoint", "GeoMonitor", NavInventory);
        yield return Page("Remote desktop", "View and control the connected endpoint", "GeoDesktop", NavDesktop);
        yield return Page("PowerShell", "Interactive remote shell over mTLS", "GeoShell", NavShell);
        yield return Page("Files", "Remote file manager", "GeoFolder", NavFiles);
        yield return Page("Services & tasks", "Services & scheduled tasks", "GeoServices", NavServices);
        yield return Page("Hosts & blocker", "Hosts file editor & website blocker", "GeoShield", NavHosts);
        yield return Page("System & settings", "Device overview and remote settings", "GeoSettings", NavSystem);
        yield return Page("Deploy", "Software & script deploy", "GeoDeploy", NavDeploy);
        yield return Page("Windows Update", "Windows Update", "GeoUpdates", NavUpdates);
        yield return Page("Script library", "Script library & multi-endpoint runs", "GeoScript", NavScripts);
        yield return Page("AI Assistant", "AI Diagnostics Agent (local, no API)", "GeoAi", NavAiAgent);
        yield return new PaletteItem(L.T("Server & PKI"), L.T("Server identity, PKI & console 2FA"), L.T("Page"), G("GeoInfo"),
            () => OnOpenAboutClick(this, new RoutedEventArgs()));
    }

    private void RefreshCommandPalette()
    {
        var query = HeaderSearchBox.Text.Trim();
        var items = new List<PaletteItem>();
        static bool Match(string? s, string q) => !string.IsNullOrEmpty(s) && s.Contains(q, StringComparison.CurrentCultureIgnoreCase);

        foreach (var page in PalettePages())
            if (query.Length == 0 || Match(page.Title, query) || Match(page.Detail, query))
                items.Add(page);

        var endpointIcon = (Geometry)FindResource("GeoDesktop");
        foreach (var m in _machines)
        {
            if (query.Length > 0 && !Match(m.DisplayTitle, query) && !Match(m.Address, query) && !Match(m.OsTag, query) && !Match(m.ComputerName, query))
                continue;
            var target = m;
            items.Add(new PaletteItem(m.DisplayTitle, $"{m.Address} · {m.StatusLabel}", L.T("Endpoint"), endpointIcon, () =>
            {
                NavFleet.IsChecked = true;
                MachinesList.SelectedItem = target;
                MachinesList.ScrollIntoView(target);
            }));
        }

        CommandPaletteList.ItemsSource = items.Take(40).ToList();
        if (CommandPaletteList.Items.Count > 0) CommandPaletteList.SelectedIndex = 0;
        CommandPalettePopup.IsOpen = HeaderSearchBox.IsKeyboardFocusWithin && CommandPaletteList.Items.Count > 0;
    }

    private void OnHeaderSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!HeaderSearchBox.IsKeyboardFocusWithin) return;
        RefreshCommandPalette();
    }

    private void OnHeaderSearchFocused(object sender, KeyboardFocusChangedEventArgs e) => RefreshCommandPalette();

    private void OnHeaderSearchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Clicking a palette row moves the mouse into the popup; keep it open long enough for the click to land.
        if (CommandPalettePopup.IsMouseOver) return;
        CommandPalettePopup.IsOpen = false;
    }

    private void OnHeaderSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var count = CommandPaletteList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                CommandPaletteList.SelectedIndex = (CommandPaletteList.SelectedIndex + 1) % count;
                CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when count > 0:
                CommandPaletteList.SelectedIndex = (CommandPaletteList.SelectedIndex - 1 + count) % count;
                CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                OpenPaletteItem(CommandPaletteList.SelectedItem as PaletteItem);
                e.Handled = true;
                break;
            case Key.Escape:
                CloseCommandPalette();
                e.Handled = true;
                break;
        }
    }

    private void OnCommandPaletteClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(CommandPaletteList, d) is ListBoxItem { DataContext: PaletteItem item })
            OpenPaletteItem(item);
    }

    private void OpenPaletteItem(PaletteItem? item)
    {
        if (item is null) return;
        CloseCommandPalette();
        item.Open();
    }

    private void CloseCommandPalette()
    {
        CommandPalettePopup.IsOpen = false;
        HeaderSearchBox.Text = "";
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, this);
    }
}
