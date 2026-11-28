using System.Text.Json;
using HomeRms.Agent.Linux.Core;
using HomeRms.Agent.Linux.Features;
using HomeRms.Shared;

// Offline checks of LinuxSystemOps (no bash, no systemd: only validation, detection and parsing).
var failures = new List<string>();
void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {what}");
    if (!ok) failures.Add(what);
}

List<Dictionary<string, string>> Rows(string json) => SystemCatalog.ParseTable(json).Rows.ToList();

// ---------------- Validation ----------------
Console.WriteLine("[linux] target validation");
string?[] badUnits = ["", "-H", "--host=evil", "a b", "a;reboot", "$(id)", "`id`", "a|b", "a\nb", "a'b", "a\"b", "../x", new string('a', 201)];
foreach (var u in badUnits)
    Check(LinuxSystemOps.Validate("services/start", u!, "") is not null, $"service name rejected: {Show(u!)}");
foreach (var u in new[] { "ssh.service", "getty@tty1.service", "systemd-fsck@dev-disk-by\\x2duuid-1.service", "nginx" })
    Check(LinuxSystemOps.Validate("services/restart", u, "") is null, $"service name accepted: {u}");

Check(LinuxSystemOps.Validate("services/set-startup", "ssh.service", "Manual") is null, "set-startup accepts Manual");
Check(LinuxSystemOps.Validate("services/set-startup", "ssh.service", "mask; reboot") is not null, "set-startup rejects an unknown startup type");

Check(LinuxSystemOps.Validate("tasks/run", "systemd:apt-daily.timer", "") is null, "systemd timer target accepted");
foreach (var t in new[] { "apt-daily.timer", "systemd:-x.timer", "systemd:apt-daily.service", "systemd:a;b.timer", "systemd:$(id).timer", "\\Microsoft\\Windows\\X" })
    Check(LinuxSystemOps.Validate("tasks/enable", t, "") is not null, $"task target rejected: {Show(t)}");
var cronMsg = LinuxSystemOps.Validate("tasks/disable", "cron:/etc/crontab:line 3 (root)", "");
Check(cronMsg is not null && cronMsg.StartsWith(LinuxSystemOps.NotSupportedPrefix) && cronMsg.Contains("read-only"), "cron entries are reported as read-only");

Check(LinuxSystemOps.Validate("power/restart", "", "") is null && LinuxSystemOps.Validate("power/restart", "", "30") is null, "power delay: empty / seconds accepted");
foreach (var d in new[] { "-1", "1e3", "30; reboot", "999999", "$(id)" })
    Check(LinuxSystemOps.Validate("power/shutdown", "", d) is not null, $"power delay rejected: {Show(d)}");

foreach (var h in new[] { "-host", "host-", "a.b", "a b", "a;b", new string('a', 64) })
    Check(LinuxSystemOps.Validate("system/rename", h, "") is not null, $"hostname rejected: {Show(h)}");
Check(LinuxSystemOps.Validate("system/rename", "nas-01", "") is null, "hostname accepted: nas-01");
foreach (var tz in new[] { "../../etc/passwd", "-x", "Asia/../etc", "a b", "Asia/Jerusalem;id" })
    Check(LinuxSystemOps.Validate("system/timezone", tz, "") is not null, $"time zone rejected: {Show(tz)}");
foreach (var tz in new[] { "Asia/Jerusalem", "UTC", "America/Argentina/Buenos_Aires", "Etc/GMT+2" })
    Check(LinuxSystemOps.Validate("system/timezone", tz, "") is null, $"time zone accepted: {tz}");
Check(LinuxSystemOps.Validate("power/set-plan", "balanced", "") is null && LinuxSystemOps.Validate("power/set-plan", "--x", "") is not null, "power profile validation");

// ---------------- Support matrix ----------------
Console.WriteLine("[linux] supported operations");
foreach (var key in new[] { "power/sleep", "power/lock", "power/logoff", "power/plans", "tasks/list", "tasks/run", "tasks/enable", "tasks/disable",
                            "updates/status", "updates/list-pending", "updates/install-all", "services/list", "system/network-list" })
    Check(LinuxSystemOps.SupportedOps.Contains(key), $"supported: {key}");
foreach (var key in new[] { "agent/update-now", "agent/auto-update-on", "registry/get", "updates/install-kb", "system/defender-scan", "system/hotfixes" })
{
    var msg = LinuxSystemOps.NotSupportedMessage(key);
    Check(!LinuxSystemOps.SupportedOps.Contains(key) && msg.StartsWith(LinuxSystemOps.NotSupportedPrefix), $"not supported with a clear message: {key} -> {msg}");
}

// ---------------- Package manager detection ----------------
Console.WriteLine("[linux] package manager detection");
Check(LinuxSystemOps.DetectPackageManager(b => b == "apt-get") == "apt", "apt-get -> apt");
Check(LinuxSystemOps.DetectPackageManager(b => b is "dnf" or "yum") == "dnf", "dnf preferred over yum");
Check(LinuxSystemOps.DetectPackageManager(b => b == "yum") == "yum", "yum alone -> yum");
Check(LinuxSystemOps.DetectPackageManager(b => b == "zypper") == "zypper", "zypper");
Check(LinuxSystemOps.DetectPackageManager(b => b == "pacman") == "pacman", "pacman");
Check(LinuxSystemOps.DetectPackageManager(_ => false) is null, "nothing installed -> null");

// ---------------- Parsers ----------------
Console.WriteLine("[linux] output parsers (Controller column names)");
var services = Rows(LinuxSystemOps.ParseServices(
    "ssh.service loaded active running OpenBSD Secure Shell server\n" +
    "cron.service loaded active running Regular background program processing daemon\n" +
    "apt-daily.service loaded inactive dead Daily apt download activities\n" +
    "bad.service loaded failed failed Broken \"quoted\" <b>unit</b>\n" +
    "@@HRMS@@\n" +
    "ssh.service enabled enabled\ncron.service enabled enabled\napt-daily.service static -\nbad.service masked enabled\n" +
    "getty@.service enabled enabled\nunloaded.service disabled enabled\n"));
var ssh = services.FirstOrDefault(r => r["Name"] == "ssh.service");
Check(ssh is not null && ssh["State"] == "Running" && ssh["StartMode"] == "Auto" && ssh["DisplayName"] == "OpenBSD Secure Shell server",
    "services: Name / DisplayName / State=Running / StartMode=Auto");
Check(services.First(r => r["Name"] == "apt-daily.service") is { } ad && ad["State"] == "Stopped" && ad["StartMode"] == "Manual", "services: inactive static unit -> Stopped / Manual");
Check(services.First(r => r["Name"] == "bad.service") is { } bad && bad["State"] == "Failed" && bad["StartMode"] == "Disabled" && bad["DisplayName"].Contains("<b>"),
    "services: failed masked unit -> Failed / Disabled, description kept verbatim (JSON-escaped)");
Check(services.Any(r => r["Name"] == "unloaded.service" && r["State"] == "Stopped") && !services.Any(r => r["Name"] == "getty@.service"),
    "services: unit files that are not loaded are listed; templates are skipped");

var tasks = Rows(LinuxSystemOps.ParseTasks(
    "Id=apt-daily.timer\nActiveState=active\nUnitFileState=enabled\nTriggers=apt-daily.service\nNextElapseUSecRealtime=Sat 2026-11-21 18:00:00 UTC\nLastTriggerUSec=Sat 2026-11-21 06:00:00 UTC\nDescription=Daily apt download activities\n\n" +
    "Id=fstrim.timer\nActiveState=inactive\nUnitFileState=disabled\nTriggers=fstrim.service\n\n" +
    "@@HRMS@@\n" +
    "@@HRMS@@SRC\tsystem\t/etc/crontab\nSHELL=/bin/sh\n# comment\n17 * * * * root cd / && run-parts --report /etc/cron.hourly\n\n" +
    "@@HRMS@@SRC\tuser\t/var/spool/cron/crontabs/alice\n@reboot /home/alice/start.sh\n*/5 * * * * echo \"$(date)\" >> /tmp/x\n"));
var daily = tasks.FirstOrDefault(r => r["TaskName"] == "apt-daily.timer");
Check(daily is not null && daily["Type"] == "systemd timer" && daily["State"] == "Ready" && daily["Unit"] == "apt-daily.service"
      && SystemCatalog.TargetFromRow("tasks", daily) == "systemd:apt-daily.timer"
      && LinuxSystemOps.Validate("tasks/run", SystemCatalog.TargetFromRow("tasks", daily), "") is null,
    "tasks: timer row (Type, State, Unit) and TaskPath+TaskName is a valid run target");
Check(tasks.Any(r => r["TaskName"] == "fstrim.timer" && r["State"] == "Disabled"), "tasks: disabled timer -> State=Disabled");
var cron = tasks.Where(r => r["Type"] == "cron").ToList();
Check(cron.Count == 3 && cron.All(r => r["State"] == "Read-only" && r["ReadOnly"] == "Yes"), $"tasks: 3 cron jobs, all read-only (got {cron.Count})");
Check(cron.Any(r => r["Schedule"] == "17 * * * *" && r["TaskName"].Contains("(root)") && r["Command"].StartsWith("cd /")), "tasks: system crontab user field parsed");
Check(cron.Any(r => r["Schedule"] == "@reboot" && r["TaskName"].Contains("(alice)")), "tasks: user crontab @reboot entry");
Check(cron.All(r => LinuxSystemOps.Validate("tasks/run", SystemCatalog.TargetFromRow("tasks", r), "")?.Contains("read-only") == true), "tasks: cron targets are refused as read-only");

var apt = Rows(LinuxSystemOps.ParsePending("apt", "Listing...\nopenssl/noble-updates 3.0.13-0ubuntu3.4 amd64 [upgradable from: 3.0.13-0ubuntu3.1]\nlibssl3t64/noble-updates,noble-security 3.0.13-0ubuntu3.4 amd64 [upgradable from: 3.0.13-0ubuntu3.1]\n"));
Check(apt.Count == 2 && apt[0]["Package"] == "openssl" && apt[0]["NewVersion"] == "3.0.13-0ubuntu3.4" && apt[0]["CurrentVersion"] == "3.0.13-0ubuntu3.1", "updates: apt list --upgradable");
var dnf = Rows(LinuxSystemOps.ParsePending("dnf", "\nkernel.x86_64    5.14.0-503.el9    baseos\nopenssl-libs.x86_64   1:3.2.2-6.el9   baseos\nObsoleting Packages\ngrub2.x86_64  1:2.06  baseos\n"));
Check(dnf.Count == 2 && dnf[1]["Package"] == "openssl-libs" && dnf[1]["Arch"] == "x86_64", "updates: dnf check-update (stops at Obsoleting)");
var zyp = Rows(LinuxSystemOps.ParsePending("zypper", "S | Repository | Name | Current Version | Available Version | Arch\n--+------------+------+-----------------+-------------------+-----\nv | repo-oss   | curl | 8.6.0-1.1       | 8.7.1-1.1         | x86_64\n"));
Check(zyp.Count == 1 && zyp[0]["Package"] == "curl" && zyp[0]["NewVersion"] == "8.7.1-1.1", "updates: zypper list-updates");
var pac = Rows(LinuxSystemOps.ParsePending("pacman", "linux 6.11.1.arch1-1 -> 6.11.2.arch1-1\n"));
Check(pac.Count == 1 && pac[0]["CurrentVersion"] == "6.11.1.arch1-1", "updates: pacman checkupdates");

var kv = Rows(LinuxSystemOps.ParseKeyValues("PackageManager\tapt\nKernel\t6.8.0\n"));
Check(kv.Count == 2 && kv[0]["Setting"] == "PackageManager" && kv[0]["Value"] == "apt", "status: Setting / Value table");
var net = Rows(LinuxSystemOps.ParseNetwork("L\tlo\tUNKNOWN\t00:00:00:00:00:00\nL\teth0@if5\tUP\t52:54:00:12:34:56\nA\teth0@if5\t192.168.1.20/24 fe80::1/64\n"));
Check(net.Any(r => r["Name"] == "eth0" && r["Status"] == "UP" && r["Addresses"].StartsWith("192.168.1.20")), "network: link + address merged");
var users = Rows(LinuxSystemOps.ParseUsers("root:x:0:0:root:/root:/bin/bash\ndaemon:x:1:1::/usr/sbin:/usr/sbin/nologin\nalice:x:1000:1000:Alice:/home/alice:/bin/bash\nnobody:x:65534:65534::/nonexistent:/usr/sbin/nologin\n"));
Check(users.Select(u => u["Name"]).SequenceEqual(["root", "alice"]), "users: root + regular accounts only");
var tsv = LinuxSystemOps.Tsv("PCI\tVGA compatible controller\tIntel \"UHD\" <x>\n", "Class", "Type", "FriendlyName");
Check(JsonDocument.Parse(tsv).RootElement[0].GetProperty("FriendlyName").GetString() == "Intel \"UHD\" <x>", "tsv: quotes / angle brackets survive as data");

// ---------------- Power delay normalization ----------------
Console.WriteLine("[linux] power delay normalization");
Check(LinuxSystemOps.Validate("power/restart", "", "08") is null && LinuxSystemOps.NormalizeExtra("power/restart", "08") == "8",
    "power delay '08' accepted and passed to bash as '8' (no octal error)");
Check(LinuxSystemOps.NormalizeExtra("power/shutdown", "010") == "10", "power delay '010' -> '10' (not octal 8)");
foreach (var d in new[] { "٣٠", "１２", "1٠" })
    Check(LinuxSystemOps.Validate("power/restart", "", d) is not null, $"power delay with non-ASCII digits rejected: {Show(d)}");
Check(LinuxSystemOps.NormalizeExtra("system/rename", "08") == "08", "non-power extras are left as they are");

// ---------------- Kill / deploy rules ----------------
Console.WriteLine("[linux] process kill and deploy rules");
Check(LinuxProcessRules.KillRefusal(1, 500, 1) is not null, "kill PID 1 refused");
Check(LinuxProcessRules.KillRefusal(0, 500, 1) is not null && LinuxProcessRules.KillRefusal(-7, 500, 1) is not null, "kill PID <= 0 refused");
Check(LinuxProcessRules.KillRefusal(500, 500, 1) is not null, "kill of the agent itself refused");
Check(LinuxProcessRules.KillRefusal(420, 500, 420) is not null, "kill of the agent's parent refused");
Check(LinuxProcessRules.KillRefusal(4242, 500, 1) is null, "kill of an ordinary PID allowed");
Check(LinuxProcessRules.ParentPid("1234 (my (odd) proc) S 987 1234 1234 0 -1") == 987, "parent PID parsed from /proc/self/stat (comm with spaces / parens)");
Check(LinuxProcessRules.ParentPid("garbage") is null, "unparsable stat -> no parent PID");

var appimage = LinuxProcessRules.BuildDeployCommand(".AppImage", "/var/x/abc_Tool.AppImage", "AUTO", out var appDisplay);
Check(appimage.FileName == "/var/x/abc_Tool.AppImage" && appimage.Arguments == "" && appDisplay == "abc_Tool.AppImage",
    "AppImage: run directly, controller's 'AUTO' is not passed as an argument");
var appArgs = LinuxProcessRules.BuildDeployCommand(".appimage", "/var/x/a.AppImage", "--install; reboot", out _);
Check(appArgs.FileName == "/var/x/a.AppImage" && appArgs.ArgumentList.Count == 0 && appArgs.Arguments == "--install; reboot",
    "AppImage: operator arguments are process arguments, not a bash -c string");
var deb = LinuxProcessRules.BuildDeployCommand(".deb", "/var/x/a'b.deb", "AUTO", out var debDisplay);
Check(deb.FileName == "/bin/bash" && deb.ArgumentList.Count == 4 && deb.ArgumentList[3] == "/var/x/a'b.deb" && !deb.ArgumentList[1].Contains("/var/x")
      && debDisplay.StartsWith("dpkg -i"), ".deb: package path passed as $1, never spliced into the script");
var rpm = LinuxProcessRules.BuildDeployCommand(".rpm", "/var/x/p.rpm", "", out _);
Check(rpm.ArgumentList[1].Contains("\"$1\"") && rpm.ArgumentList[3] == "/var/x/p.rpm", ".rpm: package path passed as $1");
var sh = LinuxProcessRules.BuildDeployCommand(".sh", "/var/x/s.sh", "auto", out var shDisplay);
Check(sh.FileName == "/bin/bash" && sh.Arguments == "\"/var/x/s.sh\"" && shDisplay == "bash s.sh", ".sh: 'AUTO' (any case) means no arguments");
Check(!LinuxProcessRules.AllowedDeployExtensions.Contains(".exe") && LinuxProcessRules.AllowedDeployExtensions.Contains(".AppImage"), "deploy extension allowlist");

// ---------------- Consent: auto-consent never pins ----------------
Console.WriteLine("[linux] consent / pairing");
Environment.SetEnvironmentVariable("DISPLAY", null);
Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null);
var quietOut = Console.Out;
Console.SetOut(TextWriter.Null);
var clog = new ActivityLog();
var auto = new ConsentCoordinator(clog, autoConsent: true);
var pairingApproved = auto.ApprovePairing("intruder", "pair & permanently pin this Controller");
var sessionGranted = auto.RequestGrant("paired-op", "view your screen");
var tokenBefore = auto.SessionToken;
auto.RevokeAll();
var tokenAfter = auto.SessionToken;
var manual = new ConsentCoordinator(clog, autoConsent: false);
var headlessDenied = !manual.RequestGrant("op", "view your screen") && !manual.ApprovePairing("op", "pair");
for (var i = 0; i < ActivityLog.MaxLines + 25; i++) clog.Write($"line {i}");
var snapshot = clog.Snapshot();
Console.SetOut(quietOut);
Check(!pairingApproved, "--auto-consent does NOT approve pinning a new controller (headless)");
Check(sessionGranted, "--auto-consent grants a session to an (already pinned) controller");
Check(tokenBefore.IsCancellationRequested && !tokenAfter.IsCancellationRequested && !auto.HasActiveGrant("paired-op"),
    "RevokeAll cancels live sessions, clears the grant, and new sessions get a fresh token");
Check(headlessDenied, "without --auto-consent a headless agent denies sessions and pairing prompts");
Check(snapshot.Count == ActivityLog.MaxLines && snapshot[^1].EndsWith($"line {ActivityLog.MaxLines + 24}"),
    $"activity log keeps the newest {ActivityLog.MaxLines} lines (got {snapshot.Count})");

// ---------------- CLI: fingerprints and pin store ----------------
// ---------------- Dynamic resolution (xrandr / cvt) ----------------
Console.WriteLine("[linux] display resolution: xrandr / cvt parsing and validation");
const string xrandrQuery = """
Screen 0: minimum 320 x 200, current 1920 x 1080, maximum 16384 x 16384
HDMI-1 connected primary 1920x1080+0+0 (normal left inverted right x axis y axis) 0mm x 0mm
   1920x1080     60.00*+  50.00    59.94
   1280x720      60.00    50.00    59.94
   1024x768      60.00
   2560x1440_60.00  59.96
DP-1 disconnected (normal left inverted right x axis y axis)
HDMI-2 disconnected (normal left inverted right x axis y axis)
  1600x900_60.00 (0x1c5) 118.250MHz -HSync +VSync
        h: width  1600 start 1696 end 1856 total 2112 skew    0 clock  55.99KHz
        v: height  900 start  903 end  908 total  934           clock  59.95Hz
""";
var outputs = XrandrModes.ParseQuery(xrandrQuery);
Check(outputs.Count == 3 && outputs[0] is { Name: "HDMI-1", Connected: true, Primary: true, Width: 1920, Height: 1080 },
    "xrandr: forced HDMI-1 parsed as connected primary 1920x1080");
Check(outputs[0].Modes.Count == 4 && outputs[0].CurrentMode is { Name: "1920x1080", CurrentRate: "60.00", IsPreferred: true },
    "xrandr: modes and the current one (60.00*+) parsed");
Check(outputs[2].Modes.Count == 0, "xrandr: unassociated mode details are not attached to a disconnected output");
Check(XrandrModes.PickOutput(outputs)?.Name == "HDMI-1", "xrandr: the primary connected output is picked");
var noPrimary = XrandrModes.ParseQuery("eDP-1 connected 1366x768+0+0 (normal)\n   1366x768  60.00*\nHDMI-1 connected (normal)\n   1920x1080  60.00\n");
Check(XrandrModes.PickOutput(noPrimary)?.Name == "eDP-1", "xrandr: without a primary, the first lit connected output is picked");
Check(XrandrModes.PickOutput(XrandrModes.ParseQuery("DP-1 disconnected\n")) is null, "xrandr: nothing connected -> no output");
Check(XrandrModes.FindExact(outputs[0], 2560, 1440)?.Name == "2560x1440_60.00" && XrandrModes.FindExact(outputs[0], 1920, 1080)?.Name == "1920x1080"
      && XrandrModes.FindExact(outputs[0], 1600, 900) is null, "xrandr: existing exact modes found (plain names first), missing ones not");

const string cvtOut = "# 1920x1080 59.96 Hz (CVT 2.07M9) hsync: 67.16 kHz; pclk: 173.00 MHz\nModeline \"1920x1080_60.00\"  173.00  1920 2048 2248 2576  1080 1083 1088 1120 -hsync +vsync\n";
var modeline = XrandrModes.ParseCvt(cvtOut, 1920, 1080);
Check(modeline is not null && modeline.NewModeArguments.SequenceEqual(
        ["1920x1080_60.00", "173.00", "1920", "2048", "2248", "2576", "1080", "1083", "1088", "1120", "-hsync", "+vsync"]),
    "cvt: modeline parsed into separate --newmode arguments");
Check(XrandrModes.ParseCvt(cvtOut, 1280, 720) is null, "cvt: a modeline for another size is rejected");
Check(XrandrModes.ParseCvt(cvtOut.Replace("+vsync", "+vsync; reboot"), 1920, 1080) is null, "cvt: unknown flags are rejected");
Check(XrandrModes.ParseCvt(cvtOut.Replace("2048 2248", "2248 2048"), 1920, 1080) is null, "cvt: non-increasing timings are rejected");
Check(XrandrModes.ParseCvt(cvtOut.Replace("\"1920x1080_60.00\"", "\"--output\""), 1920, 1080) is null, "cvt: option-like mode names are rejected");
Check(XrandrModes.ParseCvt("garbage", 1920, 1080) is null, "cvt: no modeline -> null");
const string gtfOut = "\n  # 1366x768 @ 60.00 Hz (GTF) hsync: 47.70 kHz; pclk: 85.86 MHz\n  Modeline \"1366x768_60.00\"  85.86  1366 1440 1584 1800  768 769 772 795  -HSync +Vsync\n\n";
Check(XrandrModes.ParseCvt(gtfOut, 1366, 768) is { Name: "1366x768_60.00" } gtf && gtf.Flags.SequenceEqual(["-hsync", "+vsync"]),
    "gtf fallback: indented modeline with -HSync +Vsync parsed");

Check(XrandrModes.CvtArguments(1920, 1080, out var cvtErr) is { } cvtArgv && cvtArgv.SequenceEqual(["1920", "1080", "60"]) && cvtErr is null,
    "cvt arguments: validated ints only");
foreach (var (w, h) in new[] { (639, 480), (640, 479), (7681, 1080), (1920, 4321), (-1920, 1080), (0, 0) })
    Check(XrandrModes.CvtArguments(w, h, out var e) is null && e is not null, $"size rejected: {w}x{h}");
foreach (var badName in new[] { "HDMI-1\n", "--output", "-x", "a b", "a;b", "$(id)", "", "HDMI-1\n--off" })
    Check(!XrandrModes.IsSafeName(badName), $"unsafe xrandr name rejected: {Show(badName)}");
Check(XrandrModes.IsSafeName("HDMI-1") && XrandrModes.IsSafeName("1920x1080_60.00") && XrandrModes.IsSafeName("eDP-1"), "xrandr names accepted: HDMI-1, 1920x1080_60.00, eDP-1");
Check(XrandrModes.IsSafeRate("59.94") && !XrandrModes.IsSafeRate("60") && !XrandrModes.IsSafeRate("-60.00"), "xrandr rates validated");

// Keys the full-screen viewer captures (Win, PrintScreen) and the left/right modifier codes WPF sends
Check(LinuxInputInjector.MapKey(0x5B) == "Super_L" && LinuxInputInjector.MapKey(0x2C) == "Print" && LinuxInputInjector.MapKey(0xA2) == "Control_L"
      && LinuxInputInjector.MapKey(0xA0) == "Shift_L" && LinuxInputInjector.MapKey(0xA4) == "Alt_L" && LinuxInputInjector.MapKey(0xBE) == "period"
      && LinuxInputInjector.MapKey(0x60) == "KP_0" && LinuxInputInjector.MapKey(0x87) == "F24" && LinuxInputInjector.MapKey(0xFF) is null,
    "xdotool key map: Win, PrintScreen, L/R modifiers, punctuation, numpad, F24");

Console.WriteLine("[linux] CLI pin management");
var fpHex = string.Concat(Enumerable.Repeat("AB", 32));
var fpColons = string.Join(":", Enumerable.Repeat("ab", 32));
Check(AgentCli.ParseFingerprint(fpColons) == fpHex && AgentCli.ParseFingerprint("sha256:" + fpHex.ToLowerInvariant()) == fpHex,
    "fingerprint accepted as AB:CD:.. / sha256:abcd..");
foreach (var badFp in new[] { "", fpHex[..62], fpHex + "AB", "zz" + fpHex, fpHex.Replace('A', 'G'), "$(id)" })
    Check(AgentCli.ParseFingerprint(badFp) is null, $"bad fingerprint rejected: {Show(badFp)}");

var pinDir = Path.Combine(Path.GetTempPath(), "homerms-linuxchecks-" + Guid.NewGuid().ToString("N"));
var pinStore = Path.Combine(pinDir, "trusted-controllers.json");
try
{
    var cliOut = new StringWriter();
    Check(AgentCli.Run(["--pin", fpColons, "--label", "my-mac"], cliOut, pinStore) == 0 &&
          HomeRms.Shared.Security.TrustedControllerStore.Load(pinStore) is [{ Label: "my-mac" } e] && e.Sha256 == fpHex,
        "--pin stores the normalized fingerprint with its label");
    Check(AgentCli.Run(["--pin", "nope"], cliOut, pinStore) == 2, "--pin with a bad fingerprint fails (exit 2)");
    if (!OperatingSystem.IsWindows())
        Check((File.GetUnixFileMode(pinStore) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0,
            "pin store is created 0600");
    var show = new StringWriter();
    AgentCli.Run(["--show-pins"], show, pinStore);
    Check(show.ToString().Contains(fpHex) && show.ToString().Contains(pinStore), "--show-pins lists the pin and the store location");
    Check(AgentCli.Run(["--reset-pins"], cliOut, pinStore) == 0 && HomeRms.Shared.Security.TrustedControllerStore.Load(pinStore).Count == 0,
        "--reset-pins removes every pin");
    Check(AgentCli.IsCommand(["--port", "7443", "--auto-consent"]) == false && AgentCli.IsCommand(["--show-pins"]), "CLI commands vs. service arguments");

    // Secret files: owner-only on Linux / macOS
    var secret = Path.Combine(pinDir, "sec", "secret.bin");
    AtomicFile.EnsurePrivateDirectory(Path.GetDirectoryName(secret)!);
    AtomicFile.WriteAllBytes(secret, [1, 2, 3], privateOnly: true);
    if (!OperatingSystem.IsWindows())
        Check(File.GetUnixFileMode(secret) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) &&
              File.GetUnixFileMode(Path.GetDirectoryName(secret)!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            "private secret file 0600 inside a 0700 directory");
    else
        Check(File.ReadAllBytes(secret).SequenceEqual(new byte[] { 1, 2, 3 }), "private secret file written (mode checks run on Linux/macOS)");
}
finally
{
    try { Directory.Delete(pinDir, recursive: true); } catch { }
}

// ---- Consent / pairing dialog language (desktop session locale) ----
Console.WriteLine("[checks] prompt language: session locale detection and Hebrew dialogs");
Check(PromptLanguage.FromVariables(null, null, "he_IL.UTF-8") == "he", "LANG=he_IL.UTF-8 -> Hebrew prompts");
Check(PromptLanguage.FromVariables("en_US.UTF-8", null, "he_IL.UTF-8") == "en", "LC_ALL wins over LANG");
Check(PromptLanguage.FromVariables(null, "he_IL.UTF-8", "en_US.UTF-8") == "he", "LC_MESSAGES wins over LANG");
Check(PromptLanguage.FromVariables(null, null, "C") == "en" && PromptLanguage.FromVariables(null, null, null) is null, "C locale -> English; nothing set -> undecided");
Check(PromptLanguage.FromEnvironText("HOME=/home/u\0LANG=he_IL.UTF-8\0DISPLAY=:0\0") == "he", "/proc/<pid>/environ parsing (NUL separated)");
Check(PromptLanguage.FromEnvironText("LANG=\"he_IL.UTF-8\"\0") == "he", "/etc/default/locale style quoted value");
PromptLanguage.Override = "he";
Check(PromptLanguage.Current == "he" && PromptLanguage.T("Home RMS: screen viewing ended") == "Home RMS: הצפייה במסך הסתיימה", "--lang he overrides the session locale");
PromptLanguage.Override = "en";
Check(PromptLanguage.Current == "en", "--lang en overrides the session locale");
PromptLanguage.Override = null;

var (heTitle, heMsg, heAllow, heDeny) = ConsentCoordinator.BuildDialogText("Dor (Office-PC)", "view your screen", grantSession: true, "he");
Check(heTitle == "Home RMS — בקשת גישה" && heAllow == "אשר" && heDeny == "דחה" && heMsg.Contains("לצפות במסך שלך") && heMsg.Contains("Dor (Office-PC)"),
    $"Hebrew access prompt: title, text and Allow/Deny labels ({heMsg})");
var (enTitle, enMsg, enAllow, enDeny) = ConsentCoordinator.BuildDialogText("Dor", "view your screen", grantSession: true, "en");
Check(enTitle == "Home RMS Access Request" && enAllow == "Allow" && enDeny == "Deny" && enMsg.Contains("wants to view your screen on this computer"),
    "English access prompt unchanged");
const string fp = "3F:A1:9C:42:7B:D0:5E:11:88:C3:0A:6F:B2:94:E7:1D";
var (_, pairMsg, _, _) = ConsentCoordinator.BuildDialogText("ctl", $"pair & permanently pin this Controller\n({fp})", grantSession: false, "he");
Check(pairMsg.Contains(fp) && pairMsg.Contains("צימוד"), "Hebrew pairing prompt shows the full controller fingerprint");
var (_, hostile, _, _) = ConsentCoordinator.BuildDialogText("<b>x</b> & `rm -rf` --title=y", "view your screen", grantSession: true, "he");
Check(!hostile.Contains('<') && !hostile.Contains('&') && !hostile.Contains('`') && !hostile.Contains("=y"), "operator name is sanitised in the Hebrew prompt too");

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("==== LINUX AGENT CHECKS PASSED ====");
    return 0;
}
Console.WriteLine("==== LINUX AGENT CHECKS FAILED ====");
foreach (var f in failures) Console.WriteLine("  - " + f);
return 1;

static string Show(string s) => s.Length > 30 ? s[..30] + "…" : s.Replace("\n", "\\n");
