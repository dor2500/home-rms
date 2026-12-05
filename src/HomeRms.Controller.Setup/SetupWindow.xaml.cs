using System.IO;
using System.Windows;
using Microsoft.Win32;
using HomeRms.Setup;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Setup;

public partial class SetupWindow : Window
{
    public SetupWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir;
        UninstallBtn.Visibility = SetupEngine.InstalledDir is null ? Visibility.Collapsed : Visibility.Visible;
        // Translate the static XAML texts before VersionSubtitle / status texts set in code are shown.
        SetupLocalizer.Apply(this);
        VersionSubtitle.Text = L.T("v{0} • Fleet Command Center • GitHub Auto-Update Ready", SetupOps.Version);
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Choose Install Folder"),
            InitialDirectory = Directory.Exists(InstallPathBox.Text) ? InstallPathBox.Text : null,
        };
        if (dlg.ShowDialog(this) == true)
            InstallPathBox.Text = dlg.FolderName;
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        var dir = InstallPathBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dir)) return;
        try { dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir)); }
        catch (Exception ex) { ShowError(ex.Message); return; }

        InstallBtn.IsEnabled = false;
        UninstallBtn.IsEnabled = false;
        StatusLabel.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        try
        {
            if (!SetupEngine.CloseRunning(dir, silent: false))
            {
                StatusLabel.Text = L.T("Installation cancelled: Home RMS Controller is still running.");
                InstallBtn.IsEnabled = UninstallBtn.IsEnabled = true;
                return;
            }

            var desktop = DesktopShortcutCheck.IsChecked == true;
            var startMenu = StartMenuCheck.IsChecked == true;
            var exePath = await Task.Run(() => SetupEngine.Install(dir, desktop, startMenu,
                (pct, text) => Dispatcher.Invoke(() => { Progress.Value = pct; StatusLabel.Text = text; })));

            StatusLabel.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            if (LaunchAfterCheck.IsChecked == true)
            {
                try { SetupEngine.Launch(exePath); }
                catch (System.ComponentModel.Win32Exception) { /* UAC prompt declined: the app stays installed */ }
            }
            Close();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            InstallBtn.IsEnabled = UninstallBtn.IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        Progress.Value = 0;
        StatusLabel.Text = L.T("Install failed: {0}", message);
        StatusLabel.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
    }

    private void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        if (!SetupEngine.Uninstall(silent: false)) return;
        StatusLabel.Text = L.T("Uninstalled Home RMS Controller.");
        UninstallBtn.Visibility = Visibility.Collapsed;
        InstallPathBox.Text = SetupEngine.DefaultInstallDir;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
