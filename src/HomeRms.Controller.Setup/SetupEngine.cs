using System.Diagnostics;
using System.IO;
using System.Windows;
using HomeRms.Setup;
using HomeRms.Shared.Localization;
using Microsoft.Win32;

namespace HomeRms.Controller.Setup;

/// <summary>
/// Installs / uninstalls the Controller for the current user (no administrator rights needed):
/// the embedded HomeRmsController.exe goes to %LocalAppData%\Programs\HomeRMS\Controller (or the chosen folder),
/// this setup copies itself there as Uninstall.exe, and an HKCU "Apps &amp; features" entry points at it.
/// The installed app never needs the setup file again.
/// </summary>
internal static class SetupEngine
{
    public const string ExeName = "HomeRmsController.exe";
    public const string UninstallerName = "Uninstall.exe";
    public const string DisplayName = "Home RMS Controller";
    private const string ShortcutName = "Home RMS Controller.lnk";
    private const string ShortcutDescription = "Home RMS Fleet Command Center";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\HomeRmsController";

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HomeRMS", "Controller");

    public static string DesktopShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);

    public static string StartMenuShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", ShortcutName);

    /// <summary>Folder of the current installation (from the Apps &amp; features entry), or null.</summary>
    public static string? InstalledDir
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath);
            return key?.GetValue("InstallLocation") as string is { Length: > 0 } dir ? dir : null;
        }
    }

    /// <summary>
    /// Makes sure no Controller runs from <paramref name="installDir"/>. Interactive: asks first (false = the user
    /// said no) and falls back to an elevated close (the Controller runs as administrator). Silent: closes it
    /// without asking; if that is not possible, the locked exe is moved aside while the new one is written.
    /// </summary>
    public static bool CloseRunning(string installDir, bool silent)
    {
        var running = SetupOps.FindRunning(Path.Combine(installDir, ExeName));
        if (running.Count == 0) return true;
        try
        {
            if (!silent && SetupDialog.Show(
                    L.T("Home RMS Controller is running. Close it now to continue? Unsaved work in it will be lost."),
                    L.T("Home RMS Controller — Setup"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return false;
            if (SetupOps.TryStop(running)) return true;
            if (!silent && SetupOps.TryStopElevated(running)) return true;
            SetupLog.Write("a running Home RMS Controller could not be closed; its exe will be moved aside");
            return true;
        }
        finally
        {
            foreach (var p in running) p.Dispose();
        }
    }

    public static string Install(string installDir, bool createDesktopShortcut = true, bool createStartMenu = true,
        Action<int, string>? progress = null)
    {
        installDir = Path.GetFullPath(installDir);
        Directory.CreateDirectory(installDir);
        var targetExe = Path.Combine(installDir, ExeName);

        progress?.Invoke(15, L.T("Extracting HomeRmsController.exe…"));
        using (var payload = typeof(SetupEngine).Assembly.GetManifestResourceStream(ExeName)
                             ?? throw new InvalidOperationException("Embedded HomeRmsController.exe payload is missing from setup."))
        {
            SetupOps.WriteFile(targetExe, payload);
        }

        // This setup doubles as the uninstaller, so the downloaded setup file can be deleted afterwards.
        progress?.Invoke(70, L.T("Registering the uninstaller…"));
        var selfPath = Environment.ProcessPath;
        var uninstallerPath = Path.Combine(installDir, UninstallerName);
        if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath) &&
            !string.Equals(Path.GetFullPath(selfPath), uninstallerPath, StringComparison.OrdinalIgnoreCase))
        {
            using var self = new FileStream(selfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            SetupOps.WriteFile(uninstallerPath, self);
        }

        progress?.Invoke(85, L.T("Creating shortcuts…"));
        if (createDesktopShortcut) SetupOps.CreateShortcut(DesktopShortcut, targetExe, installDir, ShortcutDescription);
        else SetupOps.DeleteShortcutInto(DesktopShortcut, installDir);
        if (createStartMenu) SetupOps.CreateShortcut(StartMenuShortcut, targetExe, installDir, ShortcutDescription);
        else SetupOps.DeleteShortcutInto(StartMenuShortcut, installDir);

        // Apps & features entry (always: it is how the app is uninstalled)
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
        {
            key.SetValue("DisplayName", DisplayName);
            key.SetValue("DisplayVersion", SetupOps.Version);
            key.SetValue("Publisher", SetupOps.Publisher);
            key.SetValue("DisplayIcon", $"{targetExe},0");
            key.SetValue("InstallLocation", installDir);
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            key.SetValue("URLInfoAbout", SetupOps.ProjectUrl);
            key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" --uninstall --silent");
            key.SetValue("EstimatedSize", (int)((new FileInfo(targetExe).Length + new FileInfo(uninstallerPath).Length) / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        SetupLog.Write($"installed {DisplayName} {SetupOps.Version} to {installDir}");
        progress?.Invoke(100, L.T("Installation complete!"));
        return targetExe;
    }

    /// <summary>Removes the app, its shortcuts and its Apps &amp; features entry. False when the user cancelled.</summary>
    public static bool Uninstall(bool silent)
    {
        var self = Environment.ProcessPath is { } sp ? Path.GetFullPath(sp) : null;
        var installDir = InstalledDir
                         ?? (self is not null && Path.GetFileName(self).Equals(UninstallerName, StringComparison.OrdinalIgnoreCase)
                             ? Path.GetDirectoryName(self) : null)
                         ?? DefaultInstallDir;
        installDir = Path.GetFullPath(installDir);

        if (!silent && SetupDialog.Show(L.T("Uninstall Home RMS Controller from this computer?"),
                L.T("Home RMS — Uninstall"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        var exe = Path.Combine(installDir, ExeName);
        var running = SetupOps.FindRunning(exe);
        if (running.Count > 0 && !SetupOps.TryStop(running) && !silent) SetupOps.TryStopElevated(running);
        foreach (var p in running) p.Dispose();

        Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        SetupOps.DeleteShortcutInto(DesktopShortcut, installDir);
        SetupOps.DeleteShortcutInto(StartMenuShortcut, installDir);

        var uninstaller = Path.Combine(installDir, UninstallerName);
        var files = new List<string> { exe, Path.Combine(installDir, "HomeRmsController.pdb"), Path.Combine(installDir, "HomeRms.Shared.pdb") };
        files.AddRange(SetupOps.OldCopies(exe));
        files.AddRange(SetupOps.OldCopies(uninstaller));
        foreach (var f in files) SetupOps.TryDelete(f);

        // HomeRMS\Controller, then HomeRMS itself when nothing else (e.g. the Agent) is left in it
        var parent = Path.GetDirectoryName(installDir);
        var dirs = new List<string?> { installDir };
        if (parent is not null && Path.GetFileName(parent).Equals("HomeRMS", StringComparison.OrdinalIgnoreCase)) dirs.Add(parent);

        if (self is not null && string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase))
        {
            // Uninstall.exe cannot delete itself while it runs: finish after this process exits.
            SetupOps.DeleteAfterExit(files.Where(File.Exists).Append(uninstaller), dirs);
        }
        else
        {
            SetupOps.TryDelete(uninstaller);
            foreach (var d in dirs) SetupOps.DeleteDirIfEmpty(d);
        }
        SetupLog.Write($"uninstalled {DisplayName} from {installDir}");

        if (!silent)
            SetupDialog.Show(L.T("Home RMS Controller has been uninstalled."), L.T("Home RMS"), MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    public static void Launch(string exe)
    {
        if (File.Exists(exe))
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
    }
}
