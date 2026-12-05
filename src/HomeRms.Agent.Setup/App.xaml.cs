using System.Windows;
using HomeRms.Setup;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Setup;

/// <summary>
/// HomeRmsAgent-Setup.exe (runs as administrator, like the agent itself)
/// <list type="bullet">
/// <item>(no switches) — the setup wizard.</item>
/// <item><c>--silent [--dir &lt;folder&gt;] [--no-autostart] [--no-launch]</c> — unattended install (default folder: the
/// existing installation, else %ProgramFiles%\HomeRMS\Agent); the agent starts afterwards unless --no-launch.
/// Exit code 0 = installed.</item>
/// <item><c>--uninstall [--silent]</c> — removes the agent (the Apps &amp; features entry runs
/// <c>HomeRmsAgent.exe --uninstall</c> directly, so this setup file is not needed for that).</item>
/// <item><c>--lang he|en</c> — wizard language (default: Windows' display language).</item>
/// </list>
/// Unattended runs log to %TEMP%\HomeRmsAgent-Setup.log.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown; // dialogs shown before the wizard must not end the app
        SetupLocalizer.Initialize(e.Args);
        SetupLog.Name = "HomeRmsAgent-Setup";
        var args = e.Args;
        var silent = SetupArgs.IsSilent(args);

        if (SetupArgs.Has(args, "--uninstall", "/uninstall"))
        {
            var code = 0;
            try { AgentSetupEngine.Uninstall(silent); }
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
                var dir = SetupArgs.Dir(args) ?? AgentSetupEngine.InstalledDir ?? AgentSetupEngine.DefaultInstallDir;
                AgentSetupEngine.CloseRunning(silent: true);
                var exe = AgentSetupEngine.Install(dir, startWithWindows: !SetupArgs.Has(args, "--no-autostart"));
                if (!SetupArgs.Has(args, "--no-launch")) AgentSetupEngine.Launch(exe);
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
