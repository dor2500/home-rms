using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using HomeRms.Setup;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Setup;

public partial class SetupWindow : Window
{
    private string? _installedExe;

    public SetupWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = AgentSetupEngine.InstalledDir ?? AgentSetupEngine.DefaultInstallDir;
        UninstallBtn.Visibility = AgentSetupEngine.InstalledDir is null ? Visibility.Collapsed : Visibility.Visible;
        SetupLocalizer.Apply(this);
        VersionSubtitle.Text = L.T("v{0} • Endpoint agent • Consent-first remote support", SetupOps.Version);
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
        catch (Exception ex) { SetupDialog.Show(ex.Message, L.T("Home RMS Agent — Setup"), MessageBoxButton.OK, MessageBoxImage.Error); return; }

        if (!AgentSetupEngine.CloseRunning(silent: false)) return;

        var autoStart = AutoStartCheck.IsChecked == true;
        OptionsPage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Visible;
        InstallBtn.IsEnabled = CancelBtn.IsEnabled = UninstallBtn.IsEnabled = false;
        StatusLabel.Foreground = (Brush)FindResource("TextSecondaryBrush");
        try
        {
            _installedExe = await Task.Run(() => AgentSetupEngine.Install(dir, autoStart,
                (pct, text) => Dispatcher.Invoke(() => { Progress.Value = pct; StatusLabel.Text = text; })));

            FinishDetails.Text = L.T("Installed to {0}.", dir) + " " +
                                 (autoStart ? L.T("It starts with Windows.") : L.T("It does not start with Windows: run HomeRmsAgent.exe from that folder to start it."));
            ProgressPage.Visibility = Visibility.Collapsed;
            FinishPage.Visibility = Visibility.Visible;
            InstallBtn.Visibility = CancelBtn.Visibility = UninstallBtn.Visibility = Visibility.Collapsed;
            FinishBtn.Visibility = Visibility.Visible;
            FinishBtn.Focus();
        }
        catch (Exception ex)
        {
            // Back to the options, so the folder can be changed before trying again
            Progress.Value = 0;
            ProgressPage.Visibility = Visibility.Collapsed;
            OptionsPage.Visibility = Visibility.Visible;
            InstallBtn.IsEnabled = CancelBtn.IsEnabled = UninstallBtn.IsEnabled = true;
            UninstallBtn.Visibility = AgentSetupEngine.InstalledDir is null ? Visibility.Collapsed : Visibility.Visible;
            SetupDialog.Show(L.T("Install failed: {0}", ex.Message), L.T("Home RMS Agent — Setup"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnFinishClick(object sender, RoutedEventArgs e)
    {
        if (LaunchCheck.IsChecked == true && _installedExe is not null)
        {
            try { AgentSetupEngine.Launch(_installedExe); }
            catch (Exception ex) { SetupDialog.Show(ex.Message, L.T("Home RMS Agent — Setup"), MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        Close();
    }

    private void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!AgentSetupEngine.Uninstall(silent: false)) return;
            UninstallBtn.Visibility = Visibility.Collapsed;
            InstallPathBox.Text = AgentSetupEngine.DefaultInstallDir;
        }
        catch (Exception ex)
        {
            SetupDialog.Show(ex.Message, L.T("Home RMS — Uninstall"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
