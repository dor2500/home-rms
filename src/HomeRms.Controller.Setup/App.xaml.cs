using System.IO;
using System.Windows;
using HomeRms.Setup;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Setup;

/// <summary>
/// HomeRmsController-Setup.exe
/// <list type="bullet">
/// <item>(no switches) — the setup wizard.</item>
/// <item><c>--silent [--dir &lt;folder&gt;] [--no-desktop-shortcut] [--no-start-menu] [--launch]</c> — unattended install
/// (default folder: the existing installation, else %LocalAppData%\Programs\HomeRMS\Controller). Exit code 0 = installed.</item>
/// <item><c>--uninstall [--silent]</c> — what Apps &amp; features runs (through the installed Uninstall.exe).</item>
/// <item><c>--lang he|en</c> — wizard language (default: Windows' display language).</item>
/// </list>
/// Unattended runs log to %TEMP%\HomeRmsController-Setup.log.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown; // dialogs shown before the wizard must not end the app
        SetupLocalizer.Initialize(e.Args);
        SetupLog.Name = "HomeRmsController-Setup";
        var args = e.Args;
        var silent = SetupArgs.IsSilent(args);

        if (SetupArgs.Has(args, "--uninstall", "/uninstall"))
        {
            var code = 0;
            try { SetupEngine.Uninstall(silent); }
            catch (Exception ex)
            {
                code = 1;
                SetupLog.Write($"uninstall failed: {ex}");
                if (!silent) SetupDialog.Show(ex.Message, L.T("Home RMS — Uninstall"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(code);
            return;
        }

        if (silent)
        {
            var code = 0;
            try
            {
                var dir = SetupArgs.Dir(args) ?? SetupEngine.InstalledDir ?? SetupEngine.DefaultInstallDir;
                SetupEngine.CloseRunning(dir, silent: true);
                var exe = SetupEngine.Install(dir,
                    createDesktopShortcut: !SetupArgs.Has(args, "--no-desktop-shortcut"),
                    createStartMenu: !SetupArgs.Has(args, "--no-start-menu"));
                if (SetupArgs.Has(args, "--launch")) SetupEngine.Launch(exe);
            }
            catch (Exception ex)
            {
                code = 1;
                SetupLog.Write($"install failed: {ex}");
            }
            Shutdown(code);
            return;
        }

        var win = new SetupWindow();
        MainWindow = win;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        win.Show();
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SetupOps.CleanExtractionAfterExit();
        base.OnExit(e);
    }
}
