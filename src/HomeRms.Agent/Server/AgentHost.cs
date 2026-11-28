using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using HomeRms.Agent.Core;
using HomeRms.Agent.Features;
using HomeRms.Shared;
using HomeRms.Shared.Security;
using HomeRms.Shared.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HomeRms.Agent.Server;

/// <summary>Builds the Kestrel + gRPC host that enforces mutual TLS against the deployment CA.</summary>
public static class AgentHost
{
    public static WebApplication Build(ConsentCoordinator consent, ActivityLog log, int port, AgentSecurityOptions? security = null,
        AgentAnnouncerOptions? announce = null, AgentUpdater? updater = null, IDisplaySetter? displaySetter = null)
    {
        var agentCert = DevCertificates.Load(RmsPaths.CertDir, DevCertificates.AgentFileName, RmsPaths.CertPassword);
        var caCert = DevCertificates.LoadCaPublicOnly(RmsPaths.CertDir, RmsPaths.CertPassword);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        security ??= new AgentSecurityOptions();
        var authorizer = new PinnedControllerAuthorizer(security, log.Write);

        builder.Services.AddGrpc(o =>
        {
            o.MaxReceiveMessageSize = 64 * 1024 * 1024;
            // Every RPC except GetAgentInfo / PairWith2Fa requires a pinned controller certificate
            o.Interceptors.Add<PinnedControllerInterceptor>();
        });
        builder.Services.AddSingleton(security);
        builder.Services.AddSingleton(authorizer);
        builder.Services.AddSingleton(new PairingRateLimiter(security));
        builder.Services.AddSingleton<ControllerPairing>();
        builder.Services.AddSingleton(new FileManagerOps(log.Write));
        builder.Services.AddSingleton(consent);
        // "Match my display": tests pass a fake setter so the real display of the test PC is never changed.
        var display = new DisplayResolutionController(displaySetter ?? new Win32DisplaySetter(), log);
        builder.Services.AddSingleton(display);
        builder.Services.AddSingleton(log);
        // Hosts editor / website blocker; its loopback sinkhole listener stays OFF unless enabled from the console.
        var hosts = new HomeRms.Shared.Hosts.HostsManager(null, log.Write);
        builder.Services.AddSingleton(hosts);
        // Remote agent/update-* ops; without an explicit instance (tests) checks work but applying is refused
        builder.Services.AddSingleton(updater ?? new AgentUpdater(log, [], applyDisabledReason: "Self-update is disabled in this host."));

        // "Call home": signed unicast announces to the pinned controllers that connected to this agent.
        var announcer = new AgentAnnouncer(agentCert, port, announce, security.TrustedStorePath, log.Write);
        builder.Services.AddSingleton(announcer);

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 512L * 1024 * 1024;
            k.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(15);
            k.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(5);
            k.ListenAnyIP(port, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(agentCert, https =>
                {
                    https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    https.ClientCertificateValidation = (cert, _, _) =>
                        TrustedControllerStore.ValidateAgentPeer(
                            cert, caCert, security.TrustedStorePath, onRejected: reason => log.Write($"[security] REJECTED connection: {reason}"));
                });
            });
        });

        var app = builder.Build();
        var storePath = security.TrustedStorePath;
        app.Use(async (ctx, next) =>
        {
            announcer.ObserveController(ctx.Connection.RemoteIpAddress, ctx.Connection.ClientCertificate,
                cert => TrustedControllerStore.IsPinned(cert, storePath));
            await next(ctx);
        });
        app.Lifetime.ApplicationStarted.Register(announcer.Start);
        app.Lifetime.ApplicationStopping.Register(announcer.Dispose);
        app.Lifetime.ApplicationStarted.Register(hosts.Start);
        app.Lifetime.ApplicationStopping.Register(hosts.Dispose);
        // A changed resolution goes back when the last viewer leaves, on "Stop session" and on exit.
        Action viewersLeft = () => display.ScheduleRestoreAll("viewing ended");
        Action viewingBegan = display.CancelScheduledRestore;
        consent.AllViewersLeft += viewersLeft;
        consent.ViewingBegan += viewingBegan;
        var displayRevocation = consent.RegisterRevocable(() => display.RestoreAll("session stopped on this PC"));
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            consent.AllViewersLeft -= viewersLeft;
            consent.ViewingBegan -= viewingBegan;
            displayRevocation.Dispose();
            display.RestoreAll("agent exiting");
        });
        app.MapGrpcService<RemoteManagementService>();
        log.Write($"[host] listening on port {port} (mutual TLS required)");
        return app;
    }
}
