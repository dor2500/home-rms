using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;

namespace HomeRms.Shared.Tv;

/// <summary>
/// The client certificate this app presents to Android TVs. The TV remembers it after pairing, so it is created
/// once per TV and stored (protected) with the TV. JSON shape {"cert","key"} matches the reference app.
/// </summary>
public sealed record AndroidTvIdentity(string Cert, string Key)
{
    private const string CertName = "atvremote";

    /// <summary>
    /// Mirrors the certificate androidtvremote2 makes (CA basic constraint, DNS alt name), which real TVs accept.
    /// It starts two days in the past: many TVs' clocks run behind until they sync, and a "not yet valid"
    /// certificate is refused during the handshake.
    /// </summary>
    public static AndroidTvIdentity Create()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={CertName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(CertName);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(3650));
        return new AndroidTvIdentity(cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    public string ToJson() => JsonSerializer.Serialize(new Dictionary<string, string> { ["cert"] = Cert, ["key"] = Key });

    public static AndroidTvIdentity? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return d is not null && d.TryGetValue("cert", out var c) && d.TryGetValue("key", out var k) ? new AndroidTvIdentity(c, k) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The certificate with its private key. Re-imported through PKCS#12 because Windows' TLS stack (SChannel)
    /// cannot use the ephemeral key of a certificate created from PEM as a client certificate.
    /// </summary>
    public X509Certificate2 LoadCertificate()
    {
        using var pem = X509Certificate2.CreateFromPem(Cert, Key);
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }
}

/// <summary>
/// Android TV and Google TV over the protocol of Google's TV remote app ("Android TV Remote v2"): TLS with
/// length-prefixed protobuf on two ports, 6467 to pair (a 6-character code shown on the TV) and 6466 to control.
/// Ported from universal-tv-remote (androidtv.js, based on androidtvremote2). Not yet tested on a real TV.
/// </summary>
public sealed class AndroidTvDriver : TvDriverBase
{
    public const int DefaultPairingPort = 6467;
    public const int DefaultRemotePort = 6466;
    private const string ClientName = "Home RMS";
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(6);
    /// <summary>Each pairing step waits for the TV to bring up its code dialog (androidtvremote2 allows 10 s).</summary>
    private static readonly TimeSpan PairingStepTimeout = TimeSpan.FromSeconds(10);
    /// <summary>The TV pings every 5 s and closes after 3 unanswered pings.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(16);

    /// <summary>Feature flags agreed with the TV: ping, key, IME, power, volume, app link.</summary>
    public const ulong Features = 1 | 2 | 4 | 32 | 64 | 512;
    private const int KeyShortPress = 3;
    private const int KeyPower = 26, KeyDelete = 67, KeyEnter = 66;

    public static readonly IReadOnlyDictionary<string, int> Keys = BuildKeys();
    private static Dictionary<string, int> BuildKeys()
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["HOME"] = 3, ["BACK"] = 4, ["UP"] = 19, ["DOWN"] = 20, ["LEFT"] = 21, ["RIGHT"] = 22, ["ENTER"] = 23, ["VOLUMEUP"] = 24,
            ["VOLUMEDOWN"] = 25, ["MENU"] = 82, ["QMENU"] = 176, ["STOP"] = 86, ["REWIND"] = 89, ["FASTFORWARD"] = 90, ["PLAY"] = 126,
            ["PAUSE"] = 127, ["MUTE"] = 164, ["INFO"] = 165, ["CHANNELUP"] = 166, ["CHANNELDOWN"] = 167, ["GUIDE"] = 172,
            ["RED"] = 183, ["GREEN"] = 184, ["YELLOW"] = 185, ["BLUE"] = 186,
        };
        for (var d = 0; d <= 9; d++) keys[d.ToString()] = 7 + d;
        return keys;
    }

    /// <summary>KEYCODE_TV_INPUT_HDMI_1..4.</summary>
    public static readonly IReadOnlyList<TvInput> HdmiInputs = [.. Enumerable.Range(1, 4).Select(n => new TvInput((242 + n).ToString(), $"HDMI {n}"))];

    /// <summary>The protocol cannot list apps, so common ones are offered through app links; one that is not installed does not open.</summary>
    public static readonly IReadOnlyList<TvApp> CommonApps =
    [
        new("vnd.youtube://", "YouTube"),
        new("https://www.netflix.com/title.0", "Netflix"),
        new("https://app.primevideo.com", "Prime Video"),
        new("https://www.disneyplus.com", "Disney+"),
        new("spotify://", "Spotify"),
        new("plex://", "Plex"),
        new("twitch://home", "Twitch"),
    ];

    private AndroidTvIdentity? _identity;
    private X509Certificate2? _cert;
    private SslStream? _remote;
    private TcpClient? _remoteTcp;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ulong _features;
    private long _imeCounter, _imeField;
    private bool _closedByUser;

    public AndroidTvDriver(string host, string? credentials = null, TvDriverOptions? options = null) : base(host, options)
    {
        _identity = AndroidTvIdentity.FromJson(credentials);
    }

    public override TvBrand Brand => TvBrand.AndroidTv;
    public override TvCapabilities Capabilities =>
        TvCapabilities.Apps | TvCapabilities.AppsCommon | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.PowerOff;
    public override IReadOnlyList<string> Buttons => [.. Keys.Keys];
    public override bool IsConnected => _remote is not null;
    public string? Model { get; private set; }
    public string? Vendor { get; private set; }
    private int PairingPort => Options.PairingPort ?? DefaultPairingPort;
    private int RemotePort => Options.RemotePort ?? DefaultRemotePort;

    // ---------------- pairing secret ----------------
    /// <summary>Hex string to bytes the way Node's Buffer.from(hex, 'hex') does it (an odd last nibble is dropped).</summary>
    private static byte[] HexBytes(string hex) => Convert.FromHexString(hex[..(hex.Length & ~1)]);

    /// <summary>The key parts hashed into the secret: modulus without leading zeros, exponent as "0" + hex.</summary>
    public static (byte[] Modulus, byte[] Exponent) KeyParts(RSAParameters key) =>
        (HexBytes(Convert.ToHexString(key.Modulus!).TrimStart('0')), HexBytes("0" + Convert.ToHexString(key.Exponent!).TrimStart('0')));

    /// <summary>
    /// The pairing secret proves both sides saw the code: SHA-256 over the client's and the TV's RSA modulus and
    /// exponent and the last 4 hex digits of the code. Its first byte repeats the code's first byte, which
    /// catches typing mistakes before anything is sent.
    /// </summary>
    public static byte[] PairingSecret(RSAParameters client, RSAParameters server, string code)
    {
        var c = KeyParts(client);
        var s = KeyParts(server);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { c.Modulus, c.Exponent, s.Modulus, s.Exponent, HexBytes(code[2..]) }) sha.AppendData(part);
        return sha.GetHashAndReset();
    }

    public static byte[] PairingSecret(X509Certificate2 client, X509Certificate2 server, string code)
    {
        using var ck = client.GetRSAPublicKey() ?? throw new TvException(TvErrorCode.RequestFailed, "The certificate has no RSA key");
        using var sk = server.GetRSAPublicKey() ?? throw new TvException(TvErrorCode.RequestFailed, "The TV's certificate has no RSA key");
        return PairingSecret(ck.ExportParameters(false), sk.ExportParameters(false), code);
    }

    /// <summary>Checks the typed code and returns the secret, or throws <see cref="TvErrorCode.BadPin"/>.</summary>
    public static byte[] SecretForCode(X509Certificate2 client, X509Certificate2 server, string raw)
    {
        var code = (raw ?? "").Trim().ToLowerInvariant();
        if (code.Length != 6 || !code.All(Uri.IsHexDigit)) throw new TvException(TvErrorCode.BadPin, "The code is 6 letters and digits");
        var secret = PairingSecret(client, server, code);
        if (secret[0] != Convert.ToByte(code[..2], 16)) throw new TvException(TvErrorCode.BadPin, "The code is not correct");
        return secret;
    }

    // ---------------- messages (exposed for tests) ----------------
    /// <summary>Pairing-port messages carry protocol version 2 and status 200 around the payload.</summary>
    public static byte[] Outer(params PField[] fields) => AtvProto.Frame([PField.Int(1, 2), PField.Int(2, 200), .. fields]);
    public static byte[] PairingRequestMessage(string clientName) => Outer(PField.Msg(10, PField.Str(1, "atvremote"), PField.Str(2, clientName)));
    /// <summary>Hexadecimal code, 6 symbols, client role INPUT.</summary>
    public static byte[] PairingOptionMessage() => Outer(PField.Msg(20, PField.Msg(1, PField.Int(1, 3), PField.Int(2, 6)), PField.Int(3, 1)));
    public static byte[] PairingConfigurationMessage() => Outer(PField.Msg(30, PField.Msg(1, PField.Int(1, 3), PField.Int(2, 6)), PField.Int(2, 1)));
    public static byte[] PairingSecretMessage(byte[] secret) => Outer(PField.Msg(40, PField.Bytes(1, secret)));
    public static byte[] KeyMessage(int keyCode) => AtvProto.Frame(PField.Msg(10, PField.Int(1, keyCode), PField.Int(2, KeyShortPress)));
    public static byte[] LaunchMessage(string appLink) => AtvProto.Frame(PField.Msg(90, PField.Str(1, appLink)));
    public static byte[] TextMessage(long counter, long field, string text)
    {
        var end = text.Length - 1;
        return AtvProto.Frame(PField.Msg(21, PField.Int(1, counter), PField.Int(2, field),
            PField.Msg(3, PField.Int(1, 1), PField.Msg(2, PField.Int(1, end), PField.Int(2, end), PField.Str(3, text)))));
    }

    // ---------------- TLS ----------------
    private async Task<(TcpClient Tcp, SslStream Ssl, X509Certificate2 Peer)> DialAsync(int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(HandshakeTimeout);
            try
            {
                await tcp.ConnectAsync(Host.Trim('[', ']'), port, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                tcp.Dispose();
                throw new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", ex);
            }
        }
        X509Certificate2? peer = null;
        // The TV's certificate is self-signed: it is accepted for this connection only, and pairing binds it into the secret.
        var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) =>
        {
            if (c is not null) peer = X509CertificateLoader.LoadCertificate(c.GetRawCertData());
            return true;
        });
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(HandshakeTimeout);
            var cert = _cert!;
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Host.Trim('[', ']'),
                ClientCertificates = [cert],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            ssl.Dispose();
            tcp.Dispose();
            throw;
        }
        return (tcp, ssl, peer ?? throw new TvException(TvErrorCode.RequestFailed, "The TV sent no certificate"));
    }

    private async Task WriteAsync(Stream stream, byte[] frame, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new TvException(TvErrorCode.NotConnected, "The connection to the TV closed", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Reads length-prefixed messages into a channel until the stream ends (or <paramref name="idle"/> passes without data).</summary>
    private static Channel<Dictionary<int, object>> StartReader(Stream stream, TimeSpan? idle, CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<Dictionary<int, object>>();
        _ = Task.Run(async () =>
        {
            var reader = new AtvFrameReader();
            var buffer = new byte[16384];
            Exception? error = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (idle is { } i) cts.CancelAfter(i);
                    var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    foreach (var msg in reader.Push(buffer.AsSpan(0, read))) await channel.Writer.WriteAsync(msg, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { error = ex; }
            channel.Writer.TryComplete(error is OperationCanceledException ? null : error);
        });
        return channel;
    }

    private static async Task<Dictionary<int, object>> NextAsync(Channel<Dictionary<int, object>> channel, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PairingStepTimeout);
        try
        {
            return await channel.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TvException(TvErrorCode.Timeout, "The TV did not answer in time");
        }
        catch (ChannelClosedException)
        {
            throw new TvException(TvErrorCode.PairingRejected, "The TV ended the pairing");
        }
    }

    private static void CheckStatus(Dictionary<int, object> msg)
    {
        var status = msg.Int(2);
        if (status != 200)
            throw new TvException(status == 402 ? TvErrorCode.BadPin : TvErrorCode.PairingRejected, $"The TV answered with status {status}");
    }

    // ---------------- connect ----------------
    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        _closedByUser = false;
        ResetClosed();
        if (_identity is not null)
        {
            _cert = _identity.LoadCertificate();
            try
            {
                await OpenRemoteAsync(ct).ConfigureAwait(false);
                return _identity.ToJson();
            }
            catch (TvException ex) when (ex.Code == TvErrorCode.Unreachable)
            {
                throw;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Anything else means the TV no longer accepts this certificate: pair again below.
            }
        }
        else
        {
            _identity = AndroidTvIdentity.Create();
            _cert = _identity.LoadCertificate();
        }
        await PairAsync(ct).ConfigureAwait(false);
        RaiseCredentials(_identity.ToJson());
        await OpenRemoteAsync(ct).ConfigureAwait(false);
        return _identity.ToJson();
    }

    private async Task PairAsync(CancellationToken ct)
    {
        var (tcp, ssl, server) = await DialAsync(PairingPort, ct).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var messages = StartReader(ssl, null, stop.Token);
            await WriteAsync(ssl, PairingRequestMessage(ClientName), ct).ConfigureAwait(false);
            while (true)
            {
                var msg = await NextAsync(messages, ct).ConfigureAwait(false);
                CheckStatus(msg);
                if (msg.ContainsKey(11)) await WriteAsync(ssl, PairingOptionMessage(), ct).ConfigureAwait(false);
                else if (msg.ContainsKey(20)) await WriteAsync(ssl, PairingConfigurationMessage(), ct).ConfigureAwait(false);
                else if (msg.ContainsKey(31)) break;
            }

            // The TV shows its code now. If it ends the pairing while we wait, fail the prompt. A code being checked
            // decides for itself: the TV closes right after accepting it, and the reader can finish before the
            // answer has been read.
            var accepted = false;
            var verifying = 0;
            void EndedByTv()
            {
                if (!stop.IsCancellationRequested && !Volatile.Read(ref accepted))
                    FailPendingCode(new TvException(TvErrorCode.PairingRejected, "The TV ended the pairing"));
            }
            _ = Task.Run(async () =>
            {
                try { await messages.Reader.Completion.ConfigureAwait(false); } catch { /* closed with an error */ }
                if (Volatile.Read(ref verifying) == 0) EndedByTv();
            }, CancellationToken.None);

            var client = _cert!;
            await AskForCodeAsync(TvPairingKind.Code, async raw =>
            {
                Interlocked.Increment(ref verifying);
                try
                {
                    var secret = SecretForCode(client, server, raw);
                    await WriteAsync(ssl, PairingSecretMessage(secret), ct).ConfigureAwait(false);
                    var answer = await NextAsync(messages, ct).ConfigureAwait(false);
                    CheckStatus(answer);
                    if (!answer.ContainsKey(41)) throw new TvException(TvErrorCode.PairingRejected, "The TV did not accept the code");
                    Volatile.Write(ref accepted, true);
                    return true;
                }
                finally
                {
                    if (Interlocked.Decrement(ref verifying) == 0 && messages.Reader.Completion.IsCompleted) EndedByTv();
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            ssl.Dispose();
            tcp.Dispose();
        }
    }

    private async Task OpenRemoteAsync(CancellationToken ct)
    {
        var (tcp, ssl, _) = await DialAsync(RemotePort, ct).ConfigureAwait(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var life = new CancellationTokenSource();
        var messages = StartReader(ssl, Options.RequestTimeout ?? IdleTimeout, life.Token);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in messages.Reader.ReadAllAsync(life.Token).ConfigureAwait(false))
                    await OnRemoteMessageAsync(ssl, msg, started).ConfigureAwait(false);
            }
            catch { /* closed */ }
            // TLS 1.3 reports a refused client certificate only after the handshake, as a closed session.
            started.TrySetException(new TvException(TvErrorCode.NotPaired, "The TV closed the session"));
            life.Cancel();
            ssl.Dispose();
            tcp.Dispose();
            if (ReferenceEquals(_remote, ssl))
            {
                _remote = null;
                _remoteTcp = null;
                MarkClosed(_closedByUser);
            }
        }, CancellationToken.None);

        try
        {
            await started.Task.WaitAsync(HandshakeTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            life.Cancel();
            ssl.Dispose();
            tcp.Dispose();
            if (ex is TimeoutException) throw new TvException(TvErrorCode.NotPaired, "The TV did not start the session");
            throw;
        }
        _remote = ssl;
        _remoteTcp = tcp;
    }

    private async Task OnRemoteMessageAsync(SslStream ssl, Dictionary<int, object> msg, TaskCompletionSource started)
    {
        if (msg.ContainsKey(1))
        {
            var configure = msg.Sub(1);
            var device = configure.Sub(2);
            Model = device.Str(1);
            Vendor = device.Str(2);
            _features = Features & configure.Int(1);
            await WriteAsync(ssl, AtvProto.Frame(PField.Msg(1, PField.Int(1, (long)_features),
                PField.Msg(2, PField.Int(3, 1), PField.Str(4, "1"), PField.Str(5, "atvremote"), PField.Str(6, "1.0.0"))))).ConfigureAwait(false);
        }
        else if (msg.ContainsKey(2))
        {
            await WriteAsync(ssl, AtvProto.Frame(PField.Msg(2, PField.Int(1, (long)_features)))).ConfigureAwait(false);
        }
        else if (msg.ContainsKey(8))
        {
            await WriteAsync(ssl, AtvProto.Frame(PField.Msg(9, PField.Int(1, (long)msg.Sub(8).Int(1))))).ConfigureAwait(false);
        }
        else if (msg.ContainsKey(40))
        {
            started.TrySetResult();
        }
        else if (msg.ContainsKey(50))
        {
            var volume = msg.Sub(50);
            var max = volume.Int(6) is var m and > 0 ? m : 100;
            RaiseState(new TvState((int)Math.Round(volume.Int(7) * 100.0 / max), volume.Int(8) == 1));
        }
        else if (msg.ContainsKey(20))
        {
            if (msg.Sub(20).Sub(1).Str(12) is { Length: > 0 } package) RaiseState(new TvState(AppId: package));
        }
        else if (msg.ContainsKey(21))
        {
            var edit = msg.Sub(21);
            _imeCounter = (long)edit.Int(1);
            _imeField = (long)edit.Int(2);
        }
    }

    private Task WriteRemoteAsync(byte[] frame, CancellationToken ct) =>
        WriteAsync(_remote ?? throw new TvException(TvErrorCode.NotConnected, "Not connected to the TV"), frame, ct);

    // ---------------- commands ----------------
    public override Task SendButtonAsync(string button, CancellationToken ct = default) => WriteRemoteAsync(KeyMessage(TvButtons.Map(Keys, button)), ct);
    public override Task InsertTextAsync(string text, CancellationToken ct = default) => WriteRemoteAsync(TextMessage(_imeCounter, _imeField, text), ct);

    public override async Task DeleteCharactersAsync(int count, CancellationToken ct = default)
    {
        for (var i = 0; i < Math.Max(1, count); i++) await WriteRemoteAsync(KeyMessage(KeyDelete), ct).ConfigureAwait(false);
    }

    public override Task SendEnterAsync(CancellationToken ct = default) => WriteRemoteAsync(KeyMessage(KeyEnter), ct);
    public override Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default) => Task.FromResult(CommonApps);

    public override Task LaunchAppAsync(string id, CancellationToken ct = default)
    {
        if (!CommonApps.Any(a => a.Id == id)) throw new TvException(TvErrorCode.BadInput, $"Unknown app: {id}");
        return WriteRemoteAsync(LaunchMessage(id), ct);
    }

    public override Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default) => Task.FromResult(HdmiInputs);

    public override Task SwitchInputAsync(string id, CancellationToken ct = default)
    {
        if (!HdmiInputs.Any(i => i.Id == id)) throw new TvException(TvErrorCode.BadInput, $"Unknown input: {id}");
        return WriteRemoteAsync(KeyMessage(int.Parse(id)), ct);
    }

    public override Task PowerOffAsync(CancellationToken ct = default) => WriteRemoteAsync(KeyMessage(KeyPower), ct);

    public override Task<TvInfo> GetInfoAsync(CancellationToken ct = default) =>
        Task.FromResult(new TvInfo(Model, Vendor ?? "Android TV", null, null));

    public override async ValueTask DisposeAsync()
    {
        _closedByUser = true;
        var ssl = _remote;
        _remote = null;
        ssl?.Dispose();
        _remoteTcp?.Dispose();
        _cert?.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
