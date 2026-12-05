using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Controller.Views;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller;

/// <summary>
/// Smart TVs as a device kind: saved TVs (<c>%AppData%\HomeRMS\tvs.json</c>, secrets DPAPI-protected) shown as tiles
/// on Home and as an address-book group, the Add / Edit TV drawer, and one TV session tab hosting <see cref="TvRemoteView"/>.
/// </summary>
public partial class MainWindow
{
    private TvStore _tvStore = new(TvStore.DefaultPath);
    private readonly ObservableCollection<TvProfile> _tvs = new();

    private void InitializeTvs()
    {
        // Screenshot runs use sample TVs only, and never write the real file.
        if (IsScreenshotRun) _tvStore = new TvStore(TvStore.DefaultPath) { ReadOnly = true };
        else foreach (var tv in _tvStore.Load()) _tvs.Add(tv);
        HomeTvList.ItemsSource = _tvs;
        _tvs.CollectionChanged += (_, _) => RefreshHome();

        TvView.StatusChanged += OnTvStatus;
        TvView.ConnectionChanged += _ => UpdateTvTab();
        TvView.SessionClosedByUser += () =>
        {
            if (NavTv.IsChecked == true) NavHome.IsChecked = true;
            UpdateTvTab();
        };
        TvAddView.Submitted += OnTvAddSubmitted;
        TvAddView.Cancelled += CloseTvDrawer;
        L.LanguageChanged += RefreshTvLabels;
        Closed += (_, _) =>
        {
            L.LanguageChanged -= RefreshTvLabels;
            _ = TvView.CloseAsync(byUser: true);
        };
    }

    private void SaveTvs()
    {
        try { _tvStore.Save(_tvs); }
        catch (Exception ex) { StatusText.Text = L.T("Could not save the TV list: {0}", ex.Message); }
    }

    private void RefreshTvLabels()
    {
        foreach (var tv in _tvs) tv.RefreshLocalized();
        UpdateTvTab();
    }

    /// <summary>Saved TV for a typed name or address (Home address bar).</summary>
    private TvProfile? FindTv(string? text)
    {
        var q = text?.Trim() ?? "";
        if (q.Length == 0) return null;
        return _tvs.FirstOrDefault(t => string.Equals(t.Name, q, StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(t.Host, q, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------- Session tab ----------------
    /// <summary>Opens the TV remote tab and connects (pairing when needed).</summary>
    private async Task OpenTvAsync(TvProfile tv, TvConnectOptions? options = null)
    {
        NavTv.Visibility = Visibility.Visible;
        NavTv.IsChecked = true;
        if (TvView.Profile == tv && TvView.IsConnected) { UpdateTvTab(); return; }
        TargetTitleText.Text = tv.DisplayTitle;
        UpdateTvTab(tv);
        await TvView.OpenAsync(tv, SaveTvs, options);
        UpdateTvTab();
    }

    private void UpdateTvTab(TvProfile? pending = null)
    {
        if (NavTv is null) return;
        var tv = pending ?? TvView.Profile;
        var title = tv?.DisplayTitle ?? L.T("TV remote");
        NavLabelTv.Text = title;
        NavTv.ToolTip = L.T("TV remote: {0}", title);
        NavTv.Visibility = tv is not null || NavTv.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshHome();
    }

    private async void OnTvTabCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // the close button sits inside the tab
        await TvView.CloseAsync(byUser: true);
        if (NavTv.IsChecked == true) NavHome.IsChecked = true;
        NavTv.Visibility = Visibility.Collapsed;
        NavLabelTv.Text = L.T("TV remote");
        RefreshHome();
    }

    private void OnTvStatus(string text, PaletteTone tone)
    {
        StatusText.Text = text;
        if (TvView.Profile is { } tv) TargetTitleText.Text = tv.DisplayTitle;
        var badge = tone switch
        {
            PaletteTone.Success => (L.T("TV connected"), Tone.Success),
            PaletteTone.Danger => (L.T("TV error"), Tone.Critical),
            PaletteTone.Warning => (TvView.IsConnected ? L.T("TV connected") : L.T("TV pairing"), Tone.Caution),
            _ => TvView.IsConnected ? (L.T("TV connected"), Tone.Success) : (L.T("Standby"), Tone.Neutral),
        };
        SetBadge(badge.Item1, badge.Item2);
    }

    // ---------------- Tiles ----------------
    private static TvProfile? TvTile(object sender) => (sender as FrameworkElement)?.DataContext as TvProfile;

    private void OnTvTileMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || TvTile(sender) is not { } tv) return;
        e.Handled = true;
        _ = OpenTvAsync(tv);
    }

    private void OnTvTileOpenClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is { } tv) _ = OpenTvAsync(tv);
    }

    private async void OnTvTileWakeClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is not { } tv) return;
        if (!tv.CanWake)
        {
            StatusText.Text = L.T("This TV's network address (MAC) is not known yet: connect once while it is on.");
            return;
        }
        try
        {
            foreach (var mac in new[] { tv.Mac, tv.WifiMac }.Where(m => m.Length > 0))
                await HomeRms.Shared.Network.WakeOnLan.SendAsync(mac);
            StatusText.Text = L.T("Wake-on-LAN sent to {0}", tv.DisplayTitle);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Wake-on-LAN failed: {0}", ex.Message);
        }
    }

    private void OnTvTileEditClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is { } tv) OpenTvDrawer(tv);
    }

    private async void OnTvTileForgetClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is not { } tv) return;
        var answer = RtlMessageBox.Show(this,
            L.T("Forget {0}? Its pairing key is deleted too, so the TV has to be paired again next time.", tv.DisplayTitle),
            L.T("Forget this TV"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        if (TvView.Profile == tv)
        {
            await TvView.CloseAsync(byUser: true);
            if (NavTv.IsChecked == true) NavHome.IsChecked = true;
            NavTv.Visibility = Visibility.Collapsed;
        }
        _tvs.Remove(tv);
        SaveTvs();
        StatusText.Text = L.T("Forgot {0}", tv.DisplayTitle);
    }

    // ---------------- Add / edit drawer ----------------
    private void OnAddTvClick(object sender, RoutedEventArgs e) => OpenTvDrawer(null);

    private void OpenTvDrawer(TvProfile? edit)
    {
        TvAddView.Open(edit);
        TvAddOverlay.Visibility = Visibility.Visible;
        LocalizationService.TranslateTree(TvAddOverlay);
    }

    private void CloseTvDrawer() => TvAddOverlay.Visibility = Visibility.Collapsed;

    private void OnTvAddScrimClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, TvAddOverlay)) CloseTvDrawer();
    }

    private void OnTvAddSubmitted(TvAddResult result)
    {
        CloseTvDrawer();
        var tv = result.Profile;
        if (result.IsNew)
        {
            var same = _tvs.FirstOrDefault(t => string.Equals(t.Host, tv.Host, StringComparison.OrdinalIgnoreCase) && t.Brand == tv.Brand);
            if (same is not null)
            {
                // Already saved: keep its pairing key, take the new name.
                if (tv.Name.Length > 0) same.Name = tv.Name;
                tv = same;
            }
            else _tvs.Add(tv);
        }
        SaveTvs();
        RefreshHome();
        if (result.IsNew || TvView.Profile == tv) _ = OpenTvAsync(tv, result.Options);
    }
}
