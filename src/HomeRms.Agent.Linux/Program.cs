using System.Runtime.InteropServices;
using HomeRms.Agent.Linux.Core;
using HomeRms.Agent.Linux.Server;
using HomeRms.Shared;
using HomeRms.Shared.Security;
using Microsoft.Extensions.Hosting;

// Same files for the systemd service and for 'sudo HomeRmsAgent --show-pins' etc.
AgentCli.NormalizeRootHome();

if (AgentCli.IsCommand(args))
    return AgentCli.Run(args, Console.Out);

DevCertificates.EnsureDeploymentCertificates(RmsPaths.CertDir, RmsPaths.CertPassword);

var port = ParsePort(args, RmsPaths.DefaultPort);
var autoConsent = args.Any(a => string.Equals(a, "--auto-consent", StringComparison.OrdinalIgnoreCase));
// Prompt / notice language: --lang en|he|auto (default: the desktop session's locale, see PromptLanguage).
PromptLanguage.Override = ParseValue(args, "--lang");
var logFile = ParseValue(args, "--log-file") ?? Environment.GetEnvironmentVariable("HOMERMS_LOG_FILE");

using var log = new ActivityLog(logFile);
var consent = new ConsentCoordinator(log, autoConsent);

var host = AgentHost.Build(consent, log, port);
await host.StartAsync();

using var discovery = new DiscoveryResponder(port, log);
discovery.Start();

log.Write($"[agent-linux] started (PKI synced to {RmsPaths.CertDir}, autoConsent={autoConsent})");
AgentCli.LogStartupHints(log, port, autoConsent);

// SIGUSR1 (systemctl kill -s USR1 homerms-agent / HomeRmsAgent --revoke-sessions): end every session now.
const int SigUsr1 = 10; // Linux x86 / x64 / arm / arm64
using var revokeSignal = OperatingSystem.IsLinux()
    ? PosixSignalRegistration.Create((PosixSignal)SigUsr1, ctx =>
    {
        ctx.Cancel = true;
        log.Write("[agent-linux] SIGUSR1 received: revoking all sessions");
        consent.RevokeAll();
    })
    : null;

var exit = new ManualResetEventSlim(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    exit.Set();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => exit.Set();
// SIGTERM (systemctl stop) is taken by the host's console lifetime, which stops the host instead of
// raising ProcessExit: wake up then too, or the process would hang until systemd SIGKILLs it.
host.Lifetime.ApplicationStopping.Register(exit.Set);

exit.Wait();
log.Write("[agent-linux] shutting down");
consent.RevokeAll();
await host.StopAsync(TimeSpan.FromSeconds(3));
return 0;

static int ParsePort(string[] args, int fallback)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p) && p is > 0 and < 65536)
            return p;
    return fallback;
}

static string? ParseValue(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    return null;
}
