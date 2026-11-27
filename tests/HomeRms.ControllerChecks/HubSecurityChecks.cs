using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Text;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Shared.Security;

/// <summary>
/// Central Hub hardening: Host-header (DNS rebinding) guard, sandboxed reverse proxy without upstream
/// cookies, sign-in limiter (per IP + global 2FA, separate from the console lock counter, serialized).
/// Uses a local upstream web server and in-memory relay settings; nothing on the network is contacted.
/// </summary>
internal static class HubSecurityChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        PureChecks(check);

        // Local "appliance" web UI that tries to set a cookie on the hub origin.
        using var upstream = new HttpListener();
        upstream.Prefixes.Add("http://localhost:47511/");
        upstream.Start();
        _ = Task.Run(async () =>
        {
            while (upstream.IsListening)
            {
                HttpListenerContext c;
                try { c = await upstream.GetContextAsync(); } catch { break; }
                c.Response.Headers["Set-Cookie"] = "hrms_session=attacker; Path=/";
                c.Response.ContentType = "text/html";
                var body = Encoding.UTF8.GetBytes("<html><script>fetch('/api/v2/endpoints')</script>appliance</html>");
                await c.Response.OutputStream.WriteAsync(body);
                c.Response.Close();
            }
        });

        var machines = new ObservableCollection<MachineProfile>
        {
            new() { Name = "appliance", Host = "localhost", Port = 47511, Kind = EndpointKind.WebService, WebUrl = "http://localhost:47511/" },
        };
        using var hub = new CentralHubService(() => machines, () => Task.CompletedTask, (_, _) => { },
            settings: HubRelaySettings.CreateEphemeral(requireAuth: true, allowLan: false));
        hub.Start(47500);
        check(hub.IsRunning, $"security hub started on port {hub.Port}");
        if (!hub.IsRunning) return;

        var cookies = new CookieContainer();
        using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false })
        { BaseAddress = new Uri($"http://localhost:{hub.Port}/") };
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? body = null, string? host = null)
        {
            var req = new HttpRequestMessage(method, path);
            if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            req.Headers.Add(CentralHubService.CsrfHeader, "1");
            if (host is not null) req.Headers.Host = host;
            return await http.SendAsync(req);
        }

        // ---- DNS rebinding ----
        // On the localhost-only prefix http.sys itself answers 400 for a foreign Host; on the LAN prefix
        // ("+") the hub's own guard answers 421. Either way the request never reaches a route.
        static bool Refused(HttpStatusCode s) => s is HttpStatusCode.MisdirectedRequest or HttpStatusCode.BadRequest;
        check(Refused((await Send(HttpMethod.Get, "/", host: $"evil.example:{hub.Port}")).StatusCode),
            "page requested with a foreign Host header (DNS rebinding) is refused");
        check(Refused((await Send(HttpMethod.Post, "api/auth/verify", $"{{\"code\":\"{hub.AccessKey}\"}}", host: "evil.example")).StatusCode),
            "sign-in with a foreign Host header is refused");
        check((await Send(HttpMethod.Get, "api/auth/status")).StatusCode == HttpStatusCode.OK, "Host localhost accepted");

        // LAN binding (needs elevation or a URL ACL): the hub's own guard is what refuses here.
        using (var lanHub = new CentralHubService(() => machines, () => Task.CompletedTask, (_, _) => { },
                   settings: HubRelaySettings.CreateEphemeral(requireAuth: true, allowLan: true)))
        {
            lanHub.Start(47503);
            if (lanHub.LanBound)
            {
                using var lan = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{lanHub.Port}/") };
                async Task<HttpStatusCode> Lan(string host)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "api/auth/status");
                    req.Headers.Host = host;
                    return (await lan.SendAsync(req)).StatusCode;
                }
                check(await Lan($"evil.example:{lanHub.Port}") == HttpStatusCode.MisdirectedRequest, "LAN-bound hub: rebound Host header -> 421");
                check(await Lan($"127.0.0.1:{lanHub.Port}") == HttpStatusCode.OK, "LAN-bound hub: Host 127.0.0.1 accepted");
                check(await Lan($"{Environment.MachineName}:{lanHub.Port}") == HttpStatusCode.OK, "LAN-bound hub: Host = computer name accepted");
            }
            else Console.WriteLine("  [skip] not elevated: LAN-bound Host-header checks skipped (pure checks above still ran)");
        }

        // ---- console lock counter is never touched by hub failures ----
        var consoleBefore = TwoFactorStore.LoadController();
        check((await Send(HttpMethod.Post, "api/auth/verify", "{\"code\":\"000000\"}")).StatusCode == HttpStatusCode.Unauthorized, "wrong code -> 401");
        var consoleAfter = TwoFactorStore.LoadController();
        check(consoleAfter.FailedUnlockAttempts == consoleBefore.FailedUnlockAttempts && consoleAfter.UnlockBlockedUntil == consoleBefore.UnlockBlockedUntil,
            "hub sign-in failure does not count against the console lock screen");

        // ---- TOTP only when the operator enrolled controller 2FA ----
        if (!consoleAfter.RequireOnStartupOrPair)
        {
            var current = TotpHelper.ComputeCode(consoleAfter.TotpSecret);
            check((await Send(HttpMethod.Post, "api/auth/verify", $"{{\"code\":\"{current}\"}}")).StatusCode == HttpStatusCode.Unauthorized,
                "valid TOTP of a never-enrolled (silently created) secret is refused by the hub");
        }
        else Console.WriteLine("  [skip] controller 2FA is enrolled on this PC: not-enrolled TOTP check skipped");

        check((await Send(HttpMethod.Post, "api/auth/verify", $"{{\"code\":\"{hub.AccessKey}\"}}")).StatusCode == HttpStatusCode.OK, "access key sign-in");

        // ---- sandboxed reverse proxy ----
        var proxied = await Send(HttpMethod.Get, "proxy/localhost/");
        var csp = proxied.Headers.TryGetValues("Content-Security-Policy", out var v) ? string.Join(";", v) : "";
        check(proxied.StatusCode == HttpStatusCode.OK && (await proxied.Content.ReadAsStringAsync()).Contains("appliance"), "proxied appliance page is served");
        check(csp.Contains("sandbox") && csp.Contains("allow-scripts") && csp.Contains("allow-forms") && !csp.Contains("allow-same-origin"),
            "proxied response is sandboxed (scripts/forms allowed, no allow-same-origin)");
        check(!proxied.Headers.Contains("Set-Cookie"), "upstream Set-Cookie is stripped from proxied responses");
        check(cookies.GetCookies(http.BaseAddress!)["hrms_session"]?.Value != "attacker", "hub session cookie was not overwritten by the appliance");
        check((await Send(HttpMethod.Get, "api/endpoints")).StatusCode == HttpStatusCode.OK, "hub session still valid after proxying");

        // ---- per-IP limiter under parallel load (no stale-config race) ----
        var tasks = Enumerable.Range(0, 20).Select(_ => Send(HttpMethod.Post, "api/auth/verify", "{\"code\":\"WRONG-KEY-0000\"}")).ToList();
        var codes = (await Task.WhenAll(tasks)).Select(r => r.StatusCode).ToList();
        check(codes.Count(c => c == HttpStatusCode.Unauthorized) == HubSignInLimiter.FreeAttemptsPerIp && codes.Count(c => c == HttpStatusCode.TooManyRequests) == 20 - HubSignInLimiter.FreeAttemptsPerIp,
            $"20 parallel wrong attempts: exactly {HubSignInLimiter.FreeAttemptsPerIp} evaluated, the rest 429 ({string.Join(",", codes.GroupBy(c => c).Select(g => $"{(int)g.Key}x{g.Count()}"))})");
        check((await Send(HttpMethod.Post, "api/auth/verify", $"{{\"code\":\"{hub.AccessKey}\"}}")).StatusCode == HttpStatusCode.TooManyRequests,
            "a blocked IP is refused even with the correct key until the delay expires");

        upstream.Stop();
    }

    private static void PureChecks(Action<bool, string> check)
    {
        var names = new[] { "DOR-PC", "DOR-PC.local", "dor-pc.home.lan" };
        var addrs = new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("fe80::1%12") };
        check(HubRequestGuards.IsAllowedHost("localhost:7480", names, addrs), "host guard: localhost:port");
        check(HubRequestGuards.IsAllowedHost("127.0.0.1", names, addrs) && HubRequestGuards.IsAllowedHost("[::1]:7480", names, addrs), "host guard: loopback v4 / v6");
        check(HubRequestGuards.IsAllowedHost("192.168.1.20:7480", names, addrs), "host guard: local interface IP");
        check(HubRequestGuards.IsAllowedHost("[fe80::1]:7480", names, addrs), "host guard: link-local IPv6 ignoring scope id");
        check(HubRequestGuards.IsAllowedHost("dor-pc:7480", names, addrs) && HubRequestGuards.IsAllowedHost("DOR-PC.local.", names, addrs), "host guard: computer name (any case, trailing dot)");
        check(!HubRequestGuards.IsAllowedHost("evil.example:7480", names, addrs), "host guard: rebound attacker domain refused");
        check(!HubRequestGuards.IsAllowedHost("192.168.1.21", names, addrs), "host guard: other LAN IP refused");
        check(!HubRequestGuards.IsAllowedHost("dor-pc.evil.example", names, addrs), "host guard: computer name as a subdomain of another domain refused");
        check(!HubRequestGuards.IsAllowedHost("", names, addrs) && !HubRequestGuards.IsAllowedHost("localhost:abc", names, addrs), "host guard: empty / malformed refused");

        var now = DateTimeOffset.UtcNow;
        var limiter = new HubSignInLimiter(() => now);
        for (var i = 0; i < HubSignInLimiter.FreeAttemptsPerIp - 1; i++) limiter.RegisterFailure("10.0.0.1", totpChecked: true);
        check(limiter.IpDelay("10.0.0.1") == TimeSpan.Zero, "limiter: first failures are free");
        limiter.RegisterFailure("10.0.0.1", totpChecked: true);
        check(limiter.IpDelay("10.0.0.1") == TimeSpan.FromSeconds(30), "limiter: 5th failure blocks the IP for 30 s");
        check(limiter.IpDelay("10.0.0.2") == TimeSpan.Zero, "limiter: other IPs are not blocked by one attacker");
        limiter.RegisterFailure("10.0.0.1", totpChecked: false);
        check(limiter.IpDelay("10.0.0.1") == TimeSpan.FromSeconds(60), "limiter: back-off doubles");

        // Spread over many IPs: the global 2FA counter still trips.
        for (var i = 0; i < HubSignInLimiter.FreeTotpFailures; i++) limiter.RegisterFailure($"10.0.1.{i}", totpChecked: true);
        check(limiter.TotpDelay > TimeSpan.Zero, "limiter: 2FA codes paused globally after failures from many IPs");
        limiter.RegisterSuccess("10.0.2.1", viaTotp: false);
        check(limiter.TotpDelay > TimeSpan.Zero, "limiter: an access-key sign-in does not clear the global 2FA pause");
        now += TimeSpan.FromHours(2);
        check(limiter.TotpDelay == TimeSpan.Zero && limiter.IpDelay("10.0.0.1") == TimeSpan.Zero, "limiter: delays expire");
        limiter.RegisterSuccess("10.0.0.1", viaTotp: true);
        check(limiter.IpFailures("10.0.0.1") == 0 && limiter.TotpFailures == 0, "limiter: 2FA success resets IP and global counters");
    }
}
