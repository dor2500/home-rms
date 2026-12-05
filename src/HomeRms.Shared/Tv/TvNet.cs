using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace HomeRms.Shared.Tv;

/// <summary>HTTP, WebSocket and TCP helpers shared by the TV drivers.</summary>
public static class TvNet
{
    public const int MaxResponseBytes = 5 * 1024 * 1024;
    public const int MaxImageBytes = 20 * 1024 * 1024;

    /// <summary>
    /// An HttpClient for one TV. TVs serve self-signed certificates that cannot be verified, so certificate
    /// errors are accepted, but only for requests to <paramref name="host"/>: any other host (a redirect, a
    /// rewritten URL) still gets normal validation.
    /// </summary>
    public static HttpClient CreateHttpClient(string host, TimeSpan? timeout = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
                errors == System.Net.Security.SslPolicyErrors.None || IsSameHost(request.RequestUri?.Host, host),
        };
        return new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(6) };
    }

    public static bool IsSameHost(string? a, string b) =>
        string.Equals(a?.Trim('[', ']'), b.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Host part of a URL with IPv6 literals in brackets.</summary>
    public static string UrlHost(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    public sealed record HttpResult(int Status, string Body, string? ContentType);

    /// <summary>Sends a request and reads at most <see cref="MaxResponseBytes"/> of the answer.</summary>
    public static async Task<HttpResult> SendAsync(HttpClient client, HttpMethod method, string url, string? body = null,
        string? contentType = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
        }
        foreach (var (k, v) in headers ?? []) request.Headers.TryAddWithoutValidation(k, v);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var bytes = await ReadCappedAsync(response.Content, MaxResponseBytes, ct).ConfigureAwait(false);
            return new HttpResult((int)response.StatusCode, Encoding.UTF8.GetString(bytes), response.Content.Headers.ContentType?.MediaType);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TvException(TvErrorCode.Timeout, "The TV did not answer in time", ex);
        }
    }

    /// <summary>Downloads an image (image/* only, at most 20 MB).</summary>
    public static async Task<TvImage> DownloadImageAsync(HttpClient client, string url, CancellationToken ct = default)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var mime = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            if (response.StatusCode != HttpStatusCode.OK || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new TvException(TvErrorCode.NoImage, $"Picture download failed ({(int)response.StatusCode})");
            return new TvImage(mime, await ReadCappedAsync(response.Content, MaxImageBytes, ct).ConfigureAwait(false));
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TvException(TvErrorCode.Timeout, "The picture download timed out", ex);
        }
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > max) throw new TvException(TvErrorCode.RequestFailed, "The TV sent too much data");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>True when a TCP connection to host:port opens within the timeout.</summary>
    public static async Task<bool> PortOpenAsync(string host, int port, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromMilliseconds(1500));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host.Trim('[', ']'), port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// A text WebSocket to a TV: a receive loop that raises <see cref="Message"/> for each text message, serialised
/// sends, and keep-alive pings so a half-open connection (a dropped VPN) is noticed.
/// </summary>
public sealed class TvWebSocket : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _closed;

    private TvWebSocket(ClientWebSocket ws) => _ws = ws;

    public event Action<string>? Message;
    /// <summary>Raised once when the socket closes or fails.</summary>
    public event Action? Closed;

    public bool IsOpen => _ws.State == WebSocketState.Open && Volatile.Read(ref _closed) == 0;

    /// <summary>
    /// Opens a socket. TVs serve self-signed certificates, so the certificate is accepted for this one socket,
    /// which only ever talks to the TV the user chose (no process-wide validation change).
    /// </summary>
    public static async Task<TvWebSocket> ConnectAsync(Uri uri, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        try
        {
            await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ws.Dispose();
            throw new TvException(TvErrorCode.Unreachable, $"Cannot open {uri.Scheme}://{uri.Authority}", ex);
        }
        return new TvWebSocket(ws);
    }

    /// <summary>Starts the receive loop (after the event handlers are attached).</summary>
    public void Start() => _ = Task.Run(ReceiveLoopAsync);

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + result.Count > TvNet.MaxResponseBytes) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    try { Message?.Invoke(text); }
                    catch { /* a handler bug must not kill the connection */ }
                }
            }
        }
        catch { /* closed, aborted or timed out */ }
        OnClosed();
    }

    private void OnClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        Closed?.Invoke();
    }

    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        if (!IsOpen) throw new TvException(TvErrorCode.NotConnected, "Not connected to the TV");
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            throw new TvException(TvErrorCode.NotConnected, "The connection to the TV closed", ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(false);
            }
        }
        catch { /* closing anyway */ }
        _ws.Abort();
        _ws.Dispose();
        OnClosed();
    }
}
