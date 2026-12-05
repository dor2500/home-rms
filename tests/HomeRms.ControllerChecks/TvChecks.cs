using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using HomeRms.Shared.Tv;

/// <summary>
/// Smart-TV drivers (HomeRms.Shared/Tv): message formats of every platform, the Android TV pairing secret against a
/// vector computed with the reference app (universal-tv-remote, androidtv.js), protobuf round trips, SSDP / mDNS
/// parsing, secret storage, and full flows against local fakes (webOS WebSocket, Android TV TLS, Roku HTTP).
/// Nothing here talks to a real TV.
/// </summary>
internal static class TvChecks
{
    // Two fixed RSA-1024 test certificates (openssl req -x509 -newkey rsa:1024). Test data only, no private keys.
    private const string ClientPem = """
        -----BEGIN CERTIFICATE-----
        MIICADCCAWmgAwIBAgIUcyfSKgfi5zrQtuvWt2t9DBfSGEIwDQYJKoZIhvcNAQEL
        BQAwETEPMA0GA1UEAwwGY2xpZW50MCAXDTI2MTIwNTExMTYyMVoYDzIxMjYxMTEx
        MTExNjIxWjARMQ8wDQYDVQQDDAZjbGllbnQwgZ8wDQYJKoZIhvcNAQEBBQADgY0A
        MIGJAoGBAKAhCce617BRl6pXRHNUWVqdln3hgvDQdKhOQb5ylmvdgmLK3WPVXTU4
        V4m28s5K6SsvlC66Z5xLIWON5QuBNzdZLYYOXXNmuEV096uy5QhV1xwAGJ6DMT0i
        HrKihycL9+SxqHUrGoVZK+1pa8784eZsYM0JUASqOEi+QzZoSCWhAgMBAAGjUzBR
        MB0GA1UdDgQWBBR80xSljGTA+VD53QZFpb0krOVCJjAfBgNVHSMEGDAWgBR80xSl
        jGTA+VD53QZFpb0krOVCJjAPBgNVHRMBAf8EBTADAQH/MA0GCSqGSIb3DQEBCwUA
        A4GBAIX3KjZIj4XdDMtz2xt1Q6nzxWVhSJ4YllK2qtCGFJFLv/yRXGnZCyepN1w4
        poR8FsLyT/XCrfXyCEgyszvz83k+P565v2QOWeisDSXZH67vRrfR1DKRwe1VvGiQ
        edAjdaeJzOY61+/MSVW/Ww4wb5VOEnXa03f3++NheR0FLwr9
        -----END CERTIFICATE-----
        """;
    private const string ServerPem = """
        -----BEGIN CERTIFICATE-----
        MIICADCCAWmgAwIBAgIUJwWp7JvjvTjR2xDMoXdJjTYzQgIwDQYJKoZIhvcNAQEL
        BQAwETEPMA0GA1UEAwwGc2VydmVyMCAXDTI2MTIwNTExMTYyMVoYDzIxMjYxMTEx
        MTExNjIxWjARMQ8wDQYDVQQDDAZzZXJ2ZXIwgZ8wDQYJKoZIhvcNAQEBBQADgY0A
        MIGJAoGBAMGQTprLkzqVoIIcLmsUQ5EMZIk4mZd33GBkmIknbh5yZdBLTPxp5onE
        VG8Em4rI+KFS8VfgognCIgc3xbxTHCeMrN1OzJ46FURTXpGLpPmxiv5FK45YSD/c
        u2UhFxG4TjPIxzS0vpWV4WPhSewgmhaWPd5s4cVmDQ8WYdlKKx0LAgMBAAGjUzBR
        MB0GA1UdDgQWBBSlaUdTX7dZCD25Li9hIilIRNZTUDAfBgNVHSMEGDAWgBSlaUdT
        X7dZCD25Li9hIilIRNZTUDAPBgNVHRMBAf8EBTADAQH/MA0GCSqGSIb3DQEBCwUA
        A4GBAIjFZ8l/48KI7/8kn0mBbZiCc8wifKh0mmHEQBjIyw4G5owBR5EGRH/laZ/n
        I/FWstbJE0v0srkjjNH4f5jefE5ekwQe/usrvAooX004czcU4Go7dHrGKfHdjucM
        zqlsrtRRblh/8vkY1QcPHmeGH3uRfZA/VAtvEfe582j7z2vr
        -----END CERTIFICATE-----
        """;

    /// <summary>pairingSecret(client, server, code) from androidtv.js (node), for the certificates above.</summary>
    private static readonly (string Code, string Hex)[] ReferenceSecrets =
    [
        ("a1b2c3", "f7d6938a2f96fb5bc6bd73ded020bf10221f6ff3a6ad54f44eae80f6fe9aded1"),
        ("000000", "5cd69f717326963ef503b622f34291e7f8826f5f3ead4ec82c9440a2f1e8e5af"),
        ("ffffff", "2c2cb781cee2c166dc6893aad517c97e60fd78d3ca67dee755a018fa7ee819c6"),
    ];

    public static void Run(Action<bool, string> check)
    {
        // ---- LG webOS ----
        var signed = WebOsDriver.BuildRegisterMessage("register_1", "PROMPT", WebOsManifest.Signed(), null);
        var sj = JsonNode.Parse(signed)!;
        check(sj["type"]!.ToString() == "register" && sj["id"]!.ToString() == "register_1" && sj["payload"]!["pairingType"]!.ToString() == "PROMPT"
              && sj["payload"]!["forcePairing"]!.GetValue<bool>() == false && sj["payload"]!["client-key"] is null
              && sj["payload"]!["manifest"]!["signatures"]![0]!["signatureVersion"]!.GetValue<int>() == 1
              && sj["payload"]!["manifest"]!["signed"]!["appId"]!.ToString() == "com.lge.test",
            "webOS: register message (signed manifest, PROMPT pairing, no client-key on first pairing)");
        var unsigned = JsonNode.Parse(WebOsDriver.BuildRegisterMessage("register_2", "PIN", WebOsManifest.Unsigned(), "KEY-1"))!;
        var perms = unsigned["payload"]!["manifest"]!["permissions"]!.AsArray().Select(p => p!.ToString()).ToList();
        check(unsigned["payload"]!["client-key"]!.ToString() == "KEY-1" && unsigned["payload"]!["pairingType"]!.ToString() == "PIN"
              && unsigned["payload"]!["manifest"]!["signatures"] is null && perms.Contains("CONTROL_POWER") && perms.Contains("TEST_SECURE")
              && perms.Count == perms.Distinct().Count(),
            "webOS: unsigned manifest (blacklisted-certificate retry) asks for every permission once and carries the client key");
        check(WebOsDriver.ClassifyRegisterError("403 Error!! certificate blacklisted") == TvErrorCode.CertBlacklisted
              && WebOsDriver.ClassifyRegisterError("403 User denied access") == TvErrorCode.PairingRejected
              && WebOsDriver.ClassifyRegisterError("500 oops") == TvErrorCode.RegisterError,
            "webOS: register errors classified (blacklisted signature / denied by the owner / other)");
        check(WebOsDriver.PointerButtonMessage("HOME") == "type:button\nname:HOME\n\n"
              && WebOsDriver.PointerMoveMessage(5, -3, false) == "type:move\ndx:5\ndy:-3\ndown:0\n\n"
              && WebOsDriver.PointerMoveMessage(1, 2, true).Contains("down:1\n")
              && WebOsDriver.PointerClickMessage == "type:click\n\n"
              && WebOsDriver.PointerScrollMessage(0, -1) == "type:scroll\ndx:0\ndy:-1\n\n",
            "webOS: pointer socket messages (button, relative move, click, scroll)");
        check(WebOsDriver.ToTvUrl("ws://192.168.1.50:3000/resources/x/netinput.pointer.sock", "10.8.0.5") == "ws://10.8.0.5:3000/resources/x/netinput.pointer.sock"
              && WebOsDriver.ToTvUrl("http://192.168.1.50:3000/resources/shot.jpg", "fd00::5") == "http://[fd00::5]:3000/resources/shot.jpg",
            "webOS: socket / image URLs are rewritten to the address we connected to (VPN-safe, IPv6 bracketed)");

        // ---- Android TV: pairing secret (reference vector) and protobuf ----
        using var client = X509CertificateLoader.LoadCertificate(Encoding.ASCII.GetBytes(ClientPem.Replace("\r", "")));
        using var server = X509CertificateLoader.LoadCertificate(Encoding.ASCII.GetBytes(ServerPem.Replace("\r", "")));
        var secretsOk = ReferenceSecrets.All(v => Convert.ToHexStringLower(AndroidTvDriver.PairingSecret(client, server, v.Code)) == v.Hex);
        check(secretsOk, "Android TV: pairing secret = SHA-256(client n,e | TV n,e | code[2..]) matches the reference implementation (3 vectors)");
        var goodCode = "f7b2c3"; // first byte of the secret for code suffix b2c3 is 0xf7 (vector 1)
        byte[]? accepted = null;
        try { accepted = AndroidTvDriver.SecretForCode(client, server, goodCode.ToUpperInvariant()); } catch { }
        check(accepted is not null && accepted[0] == 0xf7, "Android TV: a code whose first byte matches the secret is accepted (case-insensitive)");
        check(Throws(() => AndroidTvDriver.SecretForCode(client, server, "00b2c3"), TvErrorCode.BadPin)
              && Throws(() => AndroidTvDriver.SecretForCode(client, server, "12345"), TvErrorCode.BadPin)
              && Throws(() => AndroidTvDriver.SecretForCode(client, server, "zzzzzz"), TvErrorCode.BadPin),
            "Android TV: a mistyped code is refused before anything is sent (wrong check byte, length, non-hex)");

        var nested = AtvProto.Encode([PField.Int(1, 300), PField.Str(2, "atvremote"), PField.Msg(3, PField.Int(1, 0), PField.Int(2, 7)), PField.Bytes(4, [1, 2, 3]), PField.Int(5, 0)]);
        var decoded = AtvProto.Decode(nested);
        check(decoded.Int(1) == 300 && decoded.Str(2) == "atvremote" && decoded.Sub(3).Int(2) == 7 && !decoded.Sub(3).ContainsKey(1)
              && decoded.Bytes(4)!.SequenceEqual(new byte[] { 1, 2, 3 }) && !decoded.ContainsKey(5),
            "protobuf: varint / string / nested / bytes round trip; zero integers are omitted like proto3");
        check(Convert.ToHexStringLower(AtvProto.Encode([PField.Int(1, 300)])) == "08ac02" && Convert.ToHexStringLower(AtvProto.Encode([PField.Str(2, "hi")])) == "12026869",
            "protobuf: wire bytes match the protobuf spec (08 ac 02, 12 02 'hi')");
        var key = AndroidTvDriver.KeyMessage(19);
        var frames = new AtvFrameReader().Push(key.AsSpan(0, 3));
        var rest = new AtvFrameReader();
        var split = rest.Push(key.AsSpan(0, 2)).Count == 0 && rest.Push(key.AsSpan(2)) is [var km] && km.Sub(10).Int(1) == 19 && km.Sub(10).Int(2) == 3;
        check(frames.Count == 0 && split, "protobuf: length-prefixed frames survive split TCP reads (key UP = keycode 19, short press)");
        var request = new AtvFrameReader().Push(AndroidTvDriver.PairingRequestMessage("Home RMS"))[0];
        check(request.Int(1) == 2 && request.Int(2) == 200 && request.Sub(10).Str(1) == "atvremote" && request.Sub(10).Str(2) == "Home RMS",
            "Android TV: pairing request (protocol 2, status 200, service 'atvremote', client name)");
        var text = new AtvFrameReader().Push(AndroidTvDriver.TextMessage(4, 9, "hello"))[0].Sub(21);
        check(text.Int(1) == 4 && text.Int(2) == 9 && text.Sub(3).Sub(2).Str(3) == "hello" && text.Sub(3).Sub(2).Int(1) == 4,
            "Android TV: IME text message carries the TV's counter / field and the cursor at the end");
        check(new AtvFrameReader().Push(AndroidTvDriver.LaunchMessage("vnd.youtube://"))[0].Sub(90).Str(1) == "vnd.youtube://"
              && AndroidTvDriver.HdmiInputs[0].Id == "243" && AndroidTvDriver.Keys["0"] == 7 && AndroidTvDriver.Keys["9"] == 16,
            "Android TV: app link launch, HDMI input key codes, digit key codes");
        var identity = AndroidTvIdentity.Create();
        using var idCert = identity.LoadCertificate();
        var ext = idCert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        check(idCert.HasPrivateKey && ext?.CertificateAuthority == true && idCert.NotBefore < DateTime.Now.AddDays(-1)
              && idCert.GetNameInfo(X509NameType.DnsFromAlternativeName, false) == "atvremote"
              && AndroidTvIdentity.FromJson(identity.ToJson()) == identity,
            "Android TV: client certificate (RSA-2048, CA, SAN atvremote, valid from 2 days ago) survives the JSON round trip");

        // ---- Samsung, Roku, Sony, Vizio request building ----
        var sk = JsonNode.Parse(SamsungDriver.BuildKeyCommand("KEY_HOME"))!;
        check(sk["method"]!.ToString() == "ms.remote.control" && sk["params"]!["DataOfCmd"]!.ToString() == "KEY_HOME"
              && sk["params"]!["Cmd"]!.ToString() == "Click" && sk["params"]!["TypeOfRemote"]!.ToString() == "SendRemoteKey",
            "Samsung: key command");
        var st = JsonNode.Parse(SamsungDriver.BuildTextCommand("שלום"))!;
        check(Encoding.UTF8.GetString(Convert.FromBase64String(st["params"]!["Cmd"]!.ToString())) == "שלום" && st["params"]!["DataOfCmd"]!.ToString() == "base64",
            "Samsung: text is sent base64 (UTF-8)");
        var urls = new SamsungDriver("192.168.1.9", "tok/en").ChannelUrls();
        check(urls[0].StartsWith("wss://192.168.1.9:8002/api/v2/channels/samsung.remote.control?name=", StringComparison.Ordinal)
              && urls[0].EndsWith("&token=tok%2Fen", StringComparison.Ordinal) && urls[1].StartsWith("ws://192.168.1.9:8001/") && !urls[1].Contains("token"),
            "Samsung: wss 8002 with the token, then ws 8001 without it");
        check(RokuDriver.KeypressPath("Select") == "/keypress/Select" && RokuDriver.TextPaths("a b/é").SequenceEqual(new[] { "/keypress/Lit_a", "/keypress/Lit_%20", "/keypress/Lit_b", "/keypress/Lit_%2F", "/keypress/Lit_%C3%A9" }),
            "Roku: key presses and literal text paths (URL-encoded)");
        var apps = RokuDriver.ParseApps("<apps><app id=\"12\" type=\"appl\" version=\"1\">Netflix</app><app id=\"tvinput.hdmi1\">HDMI &amp; more</app></apps>");
        check(apps.Count == 2 && apps[0] == new TvApp("12", "Netflix") && apps[1].Title == "HDMI & more"
              && RokuDriver.XmlField("<device-info><is-tv>true</is-tv><model-name>Roku &#8211; TV</model-name></device-info>", "model-name") == "Roku – TV",
            "Roku: app list and device-info parsing (XML entities)");
        var rpc = JsonNode.Parse(SonyDriver.BuildRpcBody("setAudioVolume", [new JsonObject { ["target"] = "speaker", ["volume"] = "20" }], 7))!;
        check(rpc["method"]!.ToString() == "setAudioVolume" && rpc["id"]!.GetValue<int>() == 7 && rpc["version"]!.ToString() == "1.0" && rpc["params"]![0]!["volume"]!.ToString() == "20",
            "Sony: JSON-RPC body");
        var ircc = SonyDriver.BuildIrccEnvelope("AAAAAQAAAAEAAABgAw==");
        check(ircc.Contains("<IRCCCode>AAAAAQAAAAEAAABgAw==</IRCCCode>") && ircc.Contains("urn:schemas-sony-com:service:IRCC:1") && SonyDriver.BuildIrccEnvelope("<x>").Contains("&lt;x&gt;"),
            "Sony: IRCC SOAP envelope (code escaped)");
        var vk = JsonNode.Parse(VizioDriver.BuildKeyCommand(3, 8))!["KEYLIST"]![0]!;
        var vp = JsonNode.Parse(VizioDriver.BuildPairingResponse(1, "1234", 55))!;
        check(vk["CODESET"]!.GetValue<int>() == 3 && vk["CODE"]!.GetValue<int>() == 8 && vk["ACTION"]!.ToString() == "KEYPRESS"
              && vp["RESPONSE_VALUE"]!.ToString() == "1234" && vp["PAIRING_REQ_TOKEN"]!.GetValue<int>() == 55 && vp["DEVICE_ID"]!.ToString() == VizioDriver.DeviceId
              && VizioDriver.Field(JsonNode.Parse("{\"STATUS\":{\"Result\":\"success\"}}"), "status") is not null,
            "Vizio: key command, pairing answer, case-insensitive fields");

        // ---- discovery parsing ----
        var lg = TvDiscovery.ParseSsdp("HTTP/1.1 200 OK\r\nST: urn:lge-com:service:webos-second-screen:1\r\nLOCATION: http://192.168.1.50:1786/\r\nDLNADeviceName.lge.com: %5BLG%5D%20webOS%20TV%20OLED55C6V\r\n\r\n");
        var roku = TvDiscovery.ParseSsdp("HTTP/1.1 200 OK\r\nCache-Control: max-age=3600\r\nst: roku:ecp\r\nLocation: http://192.168.1.60:8060/\r\n\r\n");
        check(lg is { Brand: TvBrand.WebOs, Name: "[LG] webOS TV OLED55C6V", Location: "http://192.168.1.50:1786/" } && roku is { Brand: TvBrand.Roku }
              && TvDiscovery.ParseSsdp("HTTP/1.1 200 OK\r\nST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n\r\n") is null,
            "SSDP: LG (DLNA name decoded) and Roku answers recognised; other devices ignored");
        var search = Encoding.ASCII.GetString(TvDiscovery.SsdpSearch("roku:ecp"));
        check(search.StartsWith("M-SEARCH * HTTP/1.1\r\n") && search.Contains("MAN: \"ssdp:discover\"\r\n") && search.Contains("ST: roku:ecp\r\n") && search.EndsWith("\r\n\r\n"),
            "SSDP: M-SEARCH request");
        var mdns = BuildMdnsAnswer("_androidtvremote2._tcp.local", "Living Room TV");
        var parsed = TvDiscovery.ParseMdns(mdns);
        var q = TvDiscovery.MdnsQuery("_viziocast._tcp.local");
        check(parsed is [{ Brand: TvBrand.AndroidTv, Name: "Living Room TV" }] && TvDiscovery.ParseMdns(new byte[5]).Count == 0
              && q[5] == 1 && q[^3] == 12 && q[^2] == 0x80 && TvDiscovery.ParseMdns(TruncatedCopy(mdns)).Count == 0,
            "mDNS: PTR answer (with name compression) parsed; query asks PTR with the unicast bit; short / truncated packets are safe");

        // ---- secret storage ----
        var file = Path.Combine(Path.GetTempPath(), $"homerms-tvs-{Guid.NewGuid():N}.json");
        try
        {
            var store = new TvStore(file);
            var tv = new TvProfile { Name = "Living room", Host = "192.168.1.50", Brand = TvBrand.WebOs, Mac = "AA:BB:CC:DD:EE:FF" };
            const string secret = "client-key-0123456789abcdef";
            tv.SetSecret(secret);
            store.Save([tv]);
            var raw = File.ReadAllText(file);
            var back = store.Load().Single();
            check(!raw.Contains(secret) && raw.Contains("\"Brand\": \"webos\"") && back.GetSecret() == secret && back.Brand == TvBrand.WebOs && back.CanWake
                  && (TvSecretProtector.Encrypts ? back.ProtectedSecret.StartsWith("dpapi:") : true),
                "TV store: secret round-trips, is DPAPI-protected on disk (never plain text), brand stored by name");
            check(TvSecretProtector.Unprotect("dpapi:AAAA") is null && TvSecretProtector.Unprotect("garbage") is null && TvSecretProtector.Protect(null) == "",
                "TV store: a secret that cannot be decrypted reads as 'not paired' instead of failing");
            var readOnly = new TvStore(file) { ReadOnly = true };
            readOnly.Save([]);
            check(store.Load().Count == 1, "TV store: read-only mode (screenshot runs) never writes");
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }

        check(TvBrands.FromId("androidtv") == TvBrand.AndroidTv && TvBrands.FromId("nope") is null && TvDrivers.ProbeOrder[0] == TvBrand.Roku && TvDrivers.ProbeOrder[^1] == TvBrand.Sony,
            "brand ids and the auto-detect probe order (Roku, Samsung, LG, Vizio, Android TV, Sony)");

        // ---- Controller UX helpers (no window needed) ----
        check(HomeRms.Controller.Views.TvVisuals.Monogram("Netflix") == "N" && HomeRms.Controller.Views.TvVisuals.Monogram("Prime Video") == "PV"
              && HomeRms.Controller.Views.TvVisuals.Monogram("Disney+") == "D" && HomeRms.Controller.Views.TvVisuals.Monogram("") == "?",
            "TV apps strip: monograms for apps without an icon (Netflix → N, Prime Video → PV)");
        check(TvBrands.All.All(b => HomeRms.Controller.Views.TvVisuals.BrandBrush(b).IsFrozen)
              && TvBrands.All.Select(b => HomeRms.Controller.Views.TvVisuals.BrandBrush(b)).Distinct().Count() == TvBrands.All.Count,
            "TV tiles: one frozen gradient per brand");
        check(HomeRms.Controller.Views.TvVisuals.Decode([1, 2, 3]) is null && HomeRms.Controller.Views.TvVisuals.Decode(null) is null,
            "TV icons / screenshots: undecodable bytes give no image instead of an exception");
        var described = Enum.GetValues<TvErrorCode>().Where(c => c != TvErrorCode.RequestFailed)
            .Select(c => HomeRms.Controller.Views.TvRemoteView.Describe(new TvException(c, "detail")))
            .All(t => t.Length > 0 && !t.StartsWith("The TV reported an error", StringComparison.Ordinal));
        check(described, "TV session: every specific driver error code has its own user-facing message");
        string[] uxStrings =
        [
            "Accept on the TV", "Enter the code shown on the TV", "Add a TV", "Smart TVs", "Live screen", "Pointer",
            "The TV did not answer. Check that it is on and on the same network.", "Connected to {0}", "TV remote: {0}",
        ];
        check(uxStrings.All(s => HomeRms.Shared.Localization.L.TryGetHebrew(s, out _)),
            "TV UX strings (pairing instructions, Add TV, session) have Hebrew translations");
    }

    private static bool Throws(Action a, TvErrorCode code)
    {
        try { a(); return false; }
        catch (TvException ex) { return ex.Code == code; }
    }

    private static byte[] TruncatedCopy(byte[] b) => b[..(b.Length - 6)];

    /// <summary>An mDNS answer with one PTR record whose target uses a compression pointer back to the service name.</summary>
    private static byte[] BuildMdnsAnswer(string service, string instance)
    {
        using var ms = new MemoryStream();
        ms.Write([0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0]);
        var serviceOffset = (int)ms.Position;
        foreach (var label in service.Split('.')) { var b = Encoding.UTF8.GetBytes(label); ms.WriteByte((byte)b.Length); ms.Write(b); }
        ms.WriteByte(0);
        ms.Write([0, 12, 0, 1, 0, 0, 0x11, 0x94]);
        var inst = Encoding.UTF8.GetBytes(instance);
        var rdata = new byte[1 + inst.Length + 2];
        rdata[0] = (byte)inst.Length;
        inst.CopyTo(rdata, 1);
        rdata[^2] = (byte)(0xC0 | (serviceOffset >> 8));
        rdata[^1] = (byte)serviceOffset;
        ms.Write([(byte)(rdata.Length >> 8), (byte)rdata.Length]);
        ms.Write(rdata);
        return ms.ToArray();
    }

    // =====================================================================
    //  Local fakes: full flows without a real TV
    // =====================================================================
    public static async Task RunAsync(Action<bool, string> check)
    {
        await FakeWebOsAsync(check);
        await FakeAndroidTvAsync(check);
        await FakeRokuAsync(check);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>
    /// A fake LG TV: first register is refused as "certificate blacklisted" (newer firmware), the retry without the
    /// signature gets a PROMPT and then a client key; the pointer socket and image URLs point at another LAN address,
    /// which the driver must rewrite to the address it connected to.
    /// </summary>
    private static async Task FakeWebOsAsync(Action<bool, string> check)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var registers = new ConcurrentQueue<JsonNode>();
        var requests = new ConcurrentQueue<JsonNode>();
        var pointer = new ConcurrentQueue<string>();
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9 };
        using var stop = new CancellationTokenSource();

        async Task Serve(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url!.AbsolutePath;
            if (path == "/shot.jpg")
            {
                ctx.Response.ContentType = "image/jpeg";
                await ctx.Response.OutputStream.WriteAsync(jpeg);
                ctx.Response.Close();
                return;
            }
            if (!ctx.Request.IsWebSocketRequest) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[65536];
            async Task Send(JsonNode n) => await ws.SendAsync(Encoding.UTF8.GetBytes(n.ToJsonString()), WebSocketMessageType.Text, true, stop.Token);
            while (ws.State == WebSocketState.Open && !stop.IsCancellationRequested)
            {
                WebSocketReceiveResult r;
                try { r = await ws.ReceiveAsync(buffer, stop.Token); } catch { break; }
                if (r.MessageType == WebSocketMessageType.Close) break;
                var text = Encoding.UTF8.GetString(buffer, 0, r.Count);
                if (path == "/pointer") { pointer.Enqueue(text); continue; }
                var msg = JsonNode.Parse(text)!;
                var id = msg["id"]!.ToString();
                if (msg["type"]!.ToString() == "register")
                {
                    registers.Enqueue(msg);
                    var manifest = msg["payload"]!["manifest"]!;
                    if (manifest["signatures"] is not null) { await Send(new JsonObject { ["type"] = "error", ["id"] = id, ["error"] = "403 Error!! certificate blacklisted" }); continue; }
                    if (msg["payload"]!["client-key"]?.ToString() != "KEY-123")
                        await Send(new JsonObject { ["type"] = "response", ["id"] = id, ["payload"] = new JsonObject { ["pairingType"] = "PROMPT", ["returnValue"] = true } });
                    await Send(new JsonObject { ["type"] = "registered", ["id"] = id, ["payload"] = new JsonObject { ["client-key"] = "KEY-123" } });
                    continue;
                }
                requests.Enqueue(msg);
                JsonObject payload = msg["uri"]!.ToString() switch
                {
                    "ssap://com.webos.service.networkinput/getPointerInputSocket" => new() { ["returnValue"] = true, ["socketPath"] = $"ws://192.0.2.10:{port}/pointer" },
                    "ssap://tv/executeOneShot" => new() { ["returnValue"] = true, ["imageUri"] = $"http://192.0.2.10:{port}/shot.jpg" },
                    "ssap://com.webos.applicationManager/listLaunchPoints" => new() { ["returnValue"] = true, ["launchPoints"] = new JsonArray(new JsonObject { ["id"] = "netflix", ["title"] = "Netflix" }) },
                    "ssap://system/turnOff" => new() { ["returnValue"] = false, ["errorText"] = "401 insufficient permissions" },
                    _ => new() { ["returnValue"] = true },
                };
                await Send(new JsonObject { ["type"] = "response", ["id"] = id, ["payload"] = payload });
            }
        }

        var accept = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Serve(ctx));
            }
        });

        var options = new TvDriverOptions { Endpoints = [$"ws://localhost:{port}/"], RequestTimeout = TimeSpan.FromSeconds(5), PairingTimeout = TimeSpan.FromSeconds(10) };
        var pairings = new List<TvPairingKind>();
        string? stored = null;
        try
        {
            await using (var tv = new WebOsDriver("localhost", null, options))
            {
                tv.PairingRequested += pairings.Add;
                tv.CredentialsChanged += s => stored = s;
                var key = await tv.ConnectAsync();
                check(key == "KEY-123" && stored == "KEY-123" && pairings.SequenceEqual([TvPairingKind.Prompt]) && registers.Count == 2
                      && registers.First()["payload"]!["manifest"]!["signatures"] is not null && registers.Last()["payload"]!["manifest"]!["signatures"] is null,
                    "fake webOS: blacklisted signature -> unsigned retry -> 'accept on the TV' prompt -> client key stored");

                await tv.SendButtonAsync("home");
                await tv.MoveAsync(4, -2);
                await tv.ClickAsync();
                await tv.SetVolumeAsync(150);
                await WaitUntil(() => pointer.Count >= 3);
                check(pointer.ToArray() is ["type:button\nname:HOME\n\n", "type:move\ndx:4\ndy:-2\ndown:0\n\n", "type:click\n\n"],
                    $"fake webOS: button / move / click go over the pointer socket at the rewritten address ({pointer.Count} messages)");
                var volume = requests.FirstOrDefault(r => r["uri"]!.ToString() == "ssap://audio/setVolume");
                check(volume?["payload"]!["volume"]!.GetValue<int>() == 100, "fake webOS: setVolume request (clamped to 100)");
                var shot = await tv.CaptureAsync();
                check(shot.Mime == "image/jpeg" && shot.Data.SequenceEqual(jpeg), "fake webOS: executeOneShot picture downloaded from the rewritten image URL");
                var apps = await tv.ListAppsAsync();
                check(apps is [{ Id: "netflix", Title: "Netflix" }], "fake webOS: listLaunchPoints parsed");
                var denied = false;
                try { await tv.PowerOffAsync(); } catch (TvException ex) { denied = ex.Code == TvErrorCode.NoPermission; }
                check(denied, "fake webOS: a 401 answer surfaces as 'no permission'");
                check(await ThrowsAsync(() => tv.SendButtonAsync("BOGUS\nname:HOME"), TvErrorCode.BadInput), "fake webOS: unknown button names are refused (no field injection)");
            }

            pairings.Clear();
            await using (var again = new WebOsDriver("localhost", "KEY-123", options))
            {
                again.PairingRequested += pairings.Add;
                var key = await again.ConnectAsync();
                check(key == "KEY-123" && pairings.Count == 0 && registers.Last()["payload"]!["client-key"]!.ToString() == "KEY-123",
                    "fake webOS: reconnect with the stored client key needs no approval");
            }
        }
        catch (Exception ex)
        {
            check(false, "fake webOS flow: " + ex.Message);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    /// <summary>
    /// A fake Android TV: TLS on two ports with client certificates, the pairing handshake (options, configuration,
    /// 6-character code checked against the client and TV certificates), then the remote session (configure, start,
    /// ping) and a key press.
    /// </summary>
    private static async Task FakeAndroidTvAsync(Action<bool, string> check)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=fake-atv", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var serverCert = X509CertificateLoader.LoadPkcs12(tmp.Export(X509ContentType.Pkcs12), null);
        var pairingListener = new TcpListener(IPAddress.Loopback, 0);
        var remoteListener = new TcpListener(IPAddress.Loopback, 0);
        pairingListener.Start();
        remoteListener.Start();
        var pairingPort = ((IPEndPoint)pairingListener.LocalEndpoint).Port;
        var remotePort = ((IPEndPoint)remoteListener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var code = "";
        var secretOk = false;
        var keys = new ConcurrentQueue<int>();
        var pairedClient = (X509Certificate2?)null;
        Exception? serverError = null;

        async Task<SslStream> Accept(TcpListener l)
        {
            var tcp = await l.AcceptTcpClientAsync(stop.Token);
            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCert, ClientCertificateRequired = true }, stop.Token);
            return ssl;
        }

        async Task Pairing()
        {
            await using var ssl = await Accept(pairingListener);
            using var clientCert = X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate!.GetRawCertData());
            var reader = new AtvFrameReader();
            var buffer = new byte[8192];
            var queue = new Queue<Dictionary<int, object>>();
            async Task<Dictionary<int, object>> Next()
            {
                while (queue.Count == 0)
                {
                    var n = await ssl.ReadAsync(buffer, stop.Token);
                    if (n == 0) throw new EndOfStreamException();
                    foreach (var m in reader.Push(buffer.AsSpan(0, n))) queue.Enqueue(m);
                }
                return queue.Dequeue();
            }
            var hello = await Next();
            if (!hello.ContainsKey(10)) return;
            await ssl.WriteAsync(AndroidTvDriver.Outer(PField.Msg(11)));
            if (!(await Next()).ContainsKey(20)) return;
            await ssl.WriteAsync(AndroidTvDriver.Outer(PField.Msg(20, PField.Msg(1, PField.Int(1, 3), PField.Int(2, 6)), PField.Int(3, 1))));
            if (!(await Next()).ContainsKey(30)) return;
            // The TV picks a code whose first byte is the secret's first byte.
            var suffix = "4e7a";
            var first = AndroidTvDriver.PairingSecret(clientCert, serverCert, "00" + suffix)[0];
            code = first.ToString("x2") + suffix;
            await ssl.WriteAsync(AndroidTvDriver.Outer(PField.Msg(31)));
            var secretMsg = await Next();
            var expected = AndroidTvDriver.PairingSecret(clientCert, serverCert, code);
            secretOk = secretMsg.Sub(40).Bytes(1)?.SequenceEqual(expected) == true;
            pairedClient = X509CertificateLoader.LoadCertificate(clientCert.RawData);
            await ssl.WriteAsync(secretOk ? AndroidTvDriver.Outer(PField.Msg(41, PField.Bytes(1, expected))) : AtvProto.Frame(PField.Int(1, 2), PField.Int(2, 402)));
        }

        async Task Remote()
        {
            await using var ssl = await Accept(remoteListener);
            using var clientCert = X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate!.GetRawCertData());
            if (pairedClient is null || !clientCert.RawData.SequenceEqual(pairedClient.RawData)) return; // unknown certificate: close
            await ssl.WriteAsync(AtvProto.Frame(PField.Msg(1, PField.Int(1, 0x3FF), PField.Msg(2, PField.Str(1, "FakeTV 4K"), PField.Str(2, "Contoso")))));
            var reader = new AtvFrameReader();
            var buffer = new byte[8192];
            var sentStart = false;
            while (!stop.IsCancellationRequested)
            {
                var n = await ssl.ReadAsync(buffer, stop.Token);
                if (n == 0) return;
                foreach (var m in reader.Push(buffer.AsSpan(0, n)))
                {
                    if (m.ContainsKey(1) && !sentStart)
                    {
                        sentStart = true;
                        await ssl.WriteAsync(AtvProto.Frame(PField.Msg(8, PField.Int(1, 77))));
                        await ssl.WriteAsync(AtvProto.Frame(PField.Msg(40, PField.Int(1, 1))));
                        await ssl.WriteAsync(AtvProto.Frame(PField.Msg(50, PField.Int(6, 50), PField.Int(7, 25), PField.Int(8, 1))));
                    }
                    else if (m.ContainsKey(9)) keys.Enqueue(-(int)m.Sub(9).Int(1)); // ping answer, recorded as negative
                    else if (m.ContainsKey(10)) keys.Enqueue((int)m.Sub(10).Int(1));
                }
            }
        }

        var server = Task.Run(async () =>
        {
            try { await Pairing(); await Remote(); } catch (Exception ex) { serverError = ex; }
        });

        var options = new TvDriverOptions { PairingPort = pairingPort, RemotePort = remotePort, PairingTimeout = TimeSpan.FromSeconds(20) };
        string? stored = null;
        var states = new ConcurrentQueue<TvState>();
        try
        {
            await using var tv = new AndroidTvDriver("127.0.0.1", null, options);
            tv.CredentialsChanged += s => stored = s;
            tv.StateChanged += states.Enqueue;
            tv.PairingRequested += kind =>
            {
                _ = Task.Run(async () =>
                {
                    if (kind != TvPairingKind.Code) return;
                    await WaitUntil(() => code.Length == 6);
                    var wrong = await ThrowsAsync(() => tv.SubmitPinAsync("zz0000"), TvErrorCode.BadPin);
                    if (wrong) await tv.SubmitPinAsync(code.ToUpperInvariant());
                });
            };
            var connect = tv.ConnectAsync();
            if (await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(30))) != connect) throw new TimeoutException("connect did not finish");
            await connect;
            check(secretOk && stored is not null && AndroidTvIdentity.FromJson(stored) is not null && tv.IsConnected,
                "fake Android TV: TLS pairing on its own port, code checked, secret matches both certificates, certificate stored");
            await tv.SendButtonAsync("UP");
            await tv.SwitchInputAsync("244");
            await WaitUntil(() => keys.Count >= 3 && states.Any(s => s.Volume == 50));
            check(keys.ToArray() is [-77, 19, 244] && states.Any(s => s is { Volume: 50, Muted: true }) && tv.Model == "FakeTV 4K",
                $"fake Android TV: remote session started (configure, ping answered), key UP and HDMI 2 sent, volume state read ({string.Join(",", keys)})");
        }
        catch (Exception ex)
        {
            stop.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            check(false, "fake Android TV flow: " + ex.Message + (serverError is null ? "" : " (fake TV: " + serverError.GetType().Name + ": " + serverError.Message + ")"));
        }
        finally
        {
            stop.Cancel();
            pairingListener.Stop();
            remoteListener.Stop();
            try { await server; } catch { }
            pairedClient?.Dispose();
        }
    }

    /// <summary>A fake Roku (ECP over HTTP): device info, a key press, literal text and 403 when control is off.</summary>
    private static async Task FakeRokuAsync(Action<bool, string> check)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var posts = new ConcurrentQueue<string>();
        var disabled = false;
        using var stop = new CancellationTokenSource();
        var accept = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var path = ctx.Request.RawUrl ?? "";
                var body = "";
                if (disabled && ctx.Request.HttpMethod == "POST") ctx.Response.StatusCode = 403;
                else if (path == "/query/device-info") body = "<device-info><is-tv>true</is-tv><model-name>TCL Roku TV</model-name><wifi-mac>aa:bb:cc:00:11:22</wifi-mac></device-info>";
                else if (path == "/query/apps") body = "<apps><app id=\"12\">Netflix</app></apps>";
                else if (ctx.Request.HttpMethod == "POST") posts.Enqueue(path);
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "text/xml";
                ctx.Response.OutputStream.Write(bytes);
                ctx.Response.Close();
            }
        });
        try
        {
            await using var tv = new RokuDriver("localhost", new TvDriverOptions { BaseUrl = $"http://localhost:{port}" });
            await tv.ConnectAsync();
            var info = await tv.GetInfoAsync();
            check(tv.IsTv && info.Model == "TCL Roku TV" && tv.Capabilities.HasFlag(TvCapabilities.Inputs) && tv.Buttons.Contains("VOLUMEUP"),
                "fake Roku: device info read; a Roku TV offers inputs and volume keys");
            await tv.SendButtonAsync("ENTER");
            await tv.InsertTextAsync("hi");
            await tv.SwitchInputAsync("InputHDMI2");
            check(posts.ToArray() is ["/keypress/Select", "/keypress/Lit_h", "/keypress/Lit_i", "/keypress/InputHDMI2"], "fake Roku: key press, literal text and input switch");
            var detected = await TvDrivers.DetectAsync("localhost", new TvDrivers.ProbeOptions
            {
                RokuBase = $"http://localhost:{port}", SamsungRestBase = $"http://localhost:{port}", WebOsPort = FreePort(),
                VizioBases = [$"http://localhost:{port}"], AndroidRemotePort = FreePort(), AndroidPairingPort = FreePort(), SonyBase = $"http://localhost:{port}",
            });
            check(detected == TvBrand.Roku, "auto-detect: the fake Roku is recognised by its /query/device-info answer");
            disabled = true;
            check(await ThrowsAsync(() => tv.SendButtonAsync("HOME"), TvErrorCode.ControlDisabled), "fake Roku: 403 means network control is turned off on the Roku");
        }
        catch (Exception ex)
        {
            check(false, "fake Roku flow: " + ex.Message);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    private static async Task<bool> ThrowsAsync(Func<Task> a, TvErrorCode code)
    {
        try { await a(); return false; }
        catch (TvException ex) { return ex.Code == code; }
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(25);
    }
}
