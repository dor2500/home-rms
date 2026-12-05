using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using HomeRms.Setup;
using HomeRms.Shared.Localization;
using Microsoft.Win32;

namespace HomeRms.Agent.Setup;

/// <summary>
/// The Agent setup does not install anything itself: it extracts the embedded HomeRmsAgent.exe to a private temp
/// folder and runs the agent's own <c>--install</c> (install folder rules, elevated logon / boot tasks or the
/// per-user Run entry, firewall rules, Apps &amp; features entry), so there is exactly one implementation of that
/// security-sensitive logic. Uninstalling runs the agent's <c>--uninstall</c> the same way.
/// </summary>
internal static class AgentSetupEngine
{
    public const string ExeName = "HomeRmsAgent.exe";
    public const string DisplayName = "Home RMS Agent";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\HomeRmsAgent";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(3);

    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>Same rule as <c>HomeRmsAgent.exe --install</c>: %ProgramFiles% when elevated, else the per-user folder.</summary>
    public static string DefaultInstallDir => IsElevated
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HomeRMS", "Agent")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HomeRMS", "Agent");

    /// <summary>Folder of the current installation (from the Apps &amp; features entry), or null.</summary>
    public static string? InstalledDir
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath);
            return key?.GetValue("InstallLocation") as string is { Length: > 0 } dir ? dir : null;
        }
    }

    /// <summary>Asks before closing a running agent (it ends any live remote session). False = the user said no.</summary>
    public static bool CloseRunning(bool silent)
    {
        var running = Process.GetProcessesByName("HomeRmsAgent").Where(p => p.Id != Environment.ProcessId).ToList();
        try
        {
            if (running.Count == 0) return true;
            if (!silent && SetupDialog.Show(
                    L.T("Home RMS Agent is running. Close it now to continue? Any remote session on this computer will end."),
                    L.T("Home RMS Agent — Setup"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return false;
            if (!SetupOps.TryStop(running) && !silent) SetupOps.TryStopElevated(running);
            return true; // the agent's --install stops any copy that is left
        }
        finally
        {
            foreach (var p in running) p.Dispose();
        }
    }

    public static string Install(string installDir, bool startWithWindows, Action<int, string>? progress = null)
    {
        installDir = Path.GetFullPath(installDir);
        var args = new List<string> { "--install", "--silent", "--no-launch", "--dir", installDir, "--lang", L.Language };
        if (!startWithWindows) args.Add("--no-autostart");

        progress?.Invoke(15, L.T("Extracting HomeRmsAgent.exe…"));
        RunAgent(args, progress, 40, L.T("Installing the agent (startup, firewall, Apps & Features)…"));

        progress?.Invoke(90, L.T("Checking the installation…"));
        var exe = Path.Combine(installDir, ExeName);
        if (!File.Exists(exe))
            throw new InvalidOperationException(L.T("The agent was not installed to {0}. Details: {1}", installDir, SetupLog.PathFor(SetupLog.Name)));
        if (!string.Equals(InstalledDir is { } d ? Path.GetFullPath(d) : null, installDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("The agent was copied but not registered in Apps & Features."));

        SetupLog.Write($"installed {DisplayName} {SetupOps.Version} to {installDir} (start with Windows: {startWithWindows}, elevated: {IsElevated})");
        progress?.Invoke(100, L.T("Installation complete!"));
        return exe;
    }

    /// <summary>Runs the agent's own uninstall (silently); false when the user cancelled.</summary>
    public static bool Uninstall(bool silent)
    {
        if (!silent && SetupDialog.Show(L.T("Uninstall Home RMS Agent from this computer? Remote access to it stops."),
                L.T("Home RMS — Uninstall"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        RunAgent(["--uninstall", "--silent", "--lang", L.Language], null, 0, "");
        SetupLog.Write($"uninstalled {DisplayName}");
        if (!silent)
            SetupDialog.Show(L.T("Home RMS Agent has been uninstalled."), L.T("Home RMS"), MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    public static void Launch(string exe)
    {
        if (File.Exists(exe))
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
    }

    /// <summary>Extracts the embedded agent into a fresh temp folder, runs it with <paramref name="args"/>, waits, cleans up.</summary>
    private static void RunAgent(IReadOnlyList<string> args, Action<int, string>? progress, int pct, string status)
    {
        var temp = Path.Combine(Path.GetTempPath(), "HomeRmsAgent-Setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var agent = Path.Combine(temp, ExeName);
            using (var payload = typeof(AgentSetupEngine).Assembly.GetManifestResourceStream(ExeName)
                                 ?? throw new InvalidOperationException("Embedded HomeRmsAgent.exe payload is missing from setup."))
            using (var fs = File.Create(agent))
            {
                payload.CopyTo(fs);
            }

            progress?.Invoke(pct, status);
            var psi = new ProcessStartInfo
            {
                FileName = agent,
                UseShellExecute = false, // inherit this (elevated) token
                CreateNoWindow = true,
                WorkingDirectory = temp,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            SetupLog.Write($"running {ExeName} {string.Join(' ', args)}");
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start HomeRmsAgent.exe.");
            if (!proc.WaitForExit(StepTimeout))
            {
                try { proc.Kill(); } catch { }
                throw new TimeoutException(L.T("HomeRmsAgent.exe did not finish in time."));
            }
            SetupLog.Write($"{ExeName} exited with code {proc.ExitCode}");
            if (proc.ExitCode != 0)
                throw new InvalidOperationException(L.T("HomeRmsAgent.exe failed (exit code {0}).", proc.ExitCode));
        }
        finally
        {
            for (var i = 0; i < 20 && Directory.Exists(temp); i++)
            {
                try { Directory.Delete(temp, recursive: true); }
                catch { Thread.Sleep(250); }
            }
        }
    }
}
