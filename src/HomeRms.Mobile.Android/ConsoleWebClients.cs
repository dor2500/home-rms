using Android.Graphics;
using Android.Net.Http;
using Android.Webkit;

namespace HomeRms.Mobile.Android;

public enum ConsoleErrorKind { Unreachable, Offline, Certificate }

/// <summary>What the WebView clients need from the activity (keeps the clients free of UI code).</summary>
public interface IConsoleHost
{
    HubAddress? CurrentConsole { get; }
    void OnPageStarted(string url);
    void OnPageFinished(string url);
    void OnProgress(int percent);
    void OnMainFrameError(ConsoleErrorKind kind, string detail);
    void OpenExternal(global::Android.Net.Uri uri);
    void ShowBlockedLink();
    bool ShowFileChooser(IValueCallback callback, WebChromeClient.FileChooserParams? parameters);
    void OnRendererGone();
}

/// <summary>
/// Navigation policy: the WebView only ever shows the selected console's own origin. Links to other
/// http(s) sites open in the user's browser (without the hub cookie); every other scheme (file:,
/// content:, intent:, javascript:, data: ...) is refused. Cleartext sub-resources from *other* hosts are
/// only loaded when that host is on the private network (see <see cref="LanPolicy"/>).
/// </summary>
public sealed class ConsoleWebViewClient(IConsoleHost host) : WebViewClient
{
    public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
    {
        var url = request?.Url;
        var console = host.CurrentConsole;
        if (url is null || console is null) return true;
        if (console.IsSameOrigin(url)) return false;

        var scheme = url.Scheme?.ToLowerInvariant();
        if (request!.IsForMainFrame && scheme is "http" or "https" && request.HasGesture)
            host.OpenExternal(url);
        else if (request.IsForMainFrame && scheme is not ("http" or "https"))
            host.ShowBlockedLink();
        return true;
    }

    public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
    {
        var url = request?.Url;
        var console = host.CurrentConsole;
        if (url is null || console is null || console.IsSameOrigin(url)) return null;

        var scheme = url.Scheme?.ToLowerInvariant();
        if (scheme == "https") return null;
        if (scheme == "http" && LanPolicy.IsPrivateHostBlocking(url.Host)) return null;
        if (scheme is "data" or "blob") return null;

        // Refused: public cleartext host or a non-web scheme.
        return new WebResourceResponse("text/plain", "utf-8", 403, "Blocked by Home RMS", new Dictionary<string, string>(), new MemoryStream());
    }

    public override void OnPageStarted(WebView? view, string? url, Bitmap? favicon)
    {
        base.OnPageStarted(view, url, favicon);
        host.OnPageStarted(url ?? "");
    }

    public override void OnPageFinished(WebView? view, string? url)
    {
        base.OnPageFinished(view, url);
        host.OnPageFinished(url ?? "");
    }

    public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
    {
        base.OnReceivedError(view, request, error);
        if (request?.IsForMainFrame != true) return;
        var kind = NetworkState.IsOnline(view?.Context) ? ConsoleErrorKind.Unreachable : ConsoleErrorKind.Offline;
        host.OnMainFrameError(kind, error?.DescriptionFormatted?.ToString() ?? "");
    }

    public override void OnReceivedSslError(WebView? view, SslErrorHandler? handler, SslError? error)
    {
        handler?.Cancel(); // never proceed past an untrusted certificate
        host.OnMainFrameError(ConsoleErrorKind.Certificate, error?.PrimaryError.ToString() ?? "");
    }

    public override bool OnRenderProcessGone(WebView? view, RenderProcessGoneDetail? detail)
    {
        host.OnRendererGone();
        return true; // handled: the activity rebuilds the WebView instead of the app crashing
    }
}

public sealed class ConsoleChromeClient(IConsoleHost host) : WebChromeClient
{
    public override void OnProgressChanged(WebView? view, int newProgress) => host.OnProgress(newProgress);

    public override bool OnShowFileChooser(WebView? webView, IValueCallback? filePathCallback, FileChooserParams? fileChooserParams) =>
        filePathCallback is not null && host.ShowFileChooser(filePathCallback, fileChooserParams);

    // The console never needs camera, microphone or location.
    public override void OnPermissionRequest(PermissionRequest? request) => request?.Deny();

    public override void OnGeolocationPermissionsShowPrompt(string? origin, GeolocationPermissions.ICallback? callback) =>
        callback?.Invoke(origin, false, false);
}

public static class NetworkState
{
    public static bool IsOnline(global::Android.Content.Context? context)
    {
        if (context is null) return true;
        var cm = (global::Android.Net.ConnectivityManager?)context.GetSystemService(global::Android.Content.Context.ConnectivityService);
        var net = cm?.ActiveNetwork;
        if (cm is null) return true;
        if (net is null) return false;
        var caps = cm.GetNetworkCapabilities(net);
        return caps is not null && caps.HasCapability(global::Android.Net.NetCapability.Internet) | caps.HasTransport(global::Android.Net.TransportType.Wifi) | caps.HasTransport(global::Android.Net.TransportType.Ethernet);
    }
}
