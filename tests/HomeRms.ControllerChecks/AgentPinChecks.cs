using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using HomeRms.Controller.Services;
using HomeRms.Shared;
using HomeRms.Shared.Network;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;

/// <summary>
/// Agent certificate pinning at the TLS level: a local TLS server presents the (CA-valid) deployment agent
/// certificate; RmsConnection must refuse it when another thumbprint is pinned and accept it when it matches.
/// </summary>
internal static class AgentPinChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // SSH host keys: trust on first use, then only the pinned key.
        var nas = new HomeRms.Controller.Models.MachineProfile { Name = "nas", Host = "192.168.1.9", Kind = HomeRms.Controller.Models.EndpointKind.Nas };
        var pinnedEvents = 0;
        void OnPinned(HomeRms.Controller.Models.MachineProfile _) => pinnedEvents++;
        SshApplianceService.HostKeyPinned += OnPinned;
        check(SshApplianceService.CheckHostKey(nas, "ssh-ed25519", "SHA256:AAAA") && nas.SshHostKeyFingerprint == "SHA256:AAAA" && pinnedEvents == 1,
            "SSH: first host key is pinned (TOFU) and the profile is flagged for saving");
        check(SshApplianceService.CheckHostKey(nas, "ssh-ed25519", "SHA256:AAAA"), "SSH: the pinned host key is accepted again");
        check(!SshApplianceService.CheckHostKey(nas, "ssh-ed25519", "SHA256:BBBB") && nas.SshHostKeyFingerprint == "SHA256:AAAA" && pinnedEvents == 1,
            "SSH: a different host key is refused and the pin is kept");
        SshApplianceService.HostKeyPinned -= OnPinned;

        System.Security.Cryptography.X509Certificates.X509Certificate2 agentCert;
        try
        {
            DevCertificates.EnsureDeploymentCertificates(RmsPaths.CertDir, RmsPaths.CertPassword);
            agentCert = DevCertificates.Load(RmsPaths.CertDir, DevCertificates.AgentFileName, RmsPaths.CertPassword);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [skip] deployment certificates unavailable ({ex.Message}): TLS pin checks skipped");
            return;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(stop.Token); } catch { break; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    using (var ssl = new SslStream(c.GetStream()))
                    {
                        try
                        {
                            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                            {
                                ServerCertificate = agentCert,
                                ClientCertificateRequired = false,
                                ApplicationProtocols = [SslApplicationProtocol.Http2],
                            });
                        }
                        catch { /* the client refused us: expected for the wrong-pin case */ }
                    }
                });
            }
        });

        var realThumb = AgentAnnounce.Thumbprint(agentCert);
        async Task<RmsConnection> Dial(string? pin)
        {
            var conn = new RmsConnection("127.0.0.1", port) { PinnedThumbprint = pin };
            try { await conn.Client.GetAgentInfoAsync(new Empty(), deadline: DateTime.UtcNow.AddSeconds(5)); }
            catch { /* not a gRPC server: only the TLS validation outcome matters here */ }
            return conn;
        }

        using (var wrong = await Dial(new string('B', 64)))
            check(wrong.RejectedCertificate is not null && wrong.ServerCertificate is null,
                "CA-valid agent certificate with a different pinned thumbprint is refused (\"agent certificate changed\")");
        using (var right = await Dial(realThumb))
            check(right.RejectedCertificate is null && right.ServerCertificate is not null, "agent certificate matching the pin is accepted");
        using (var tofu = await Dial(null))
            check(tofu.ServerCertificate is not null, "no pin yet (first contact): CA-valid certificate accepted");
        check(RmsConnection.DescribeCertificateChange("pc", new string('B', 64), agentCert).Contains("certificate changed"),
            "certificate-change message is explicit");

        var peeked = await EndpointLocator.PeekServerCertificateAsync("127.0.0.1", port, TimeSpan.FromSeconds(3), CancellationToken.None);
        check(peeked is not null && AgentAnnounce.Thumbprint(peeked) == realThumb, "relocation check reads the certificate an address presents");

        stop.Cancel();
        listener.Stop();
    }
}
