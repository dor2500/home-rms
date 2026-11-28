using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Webkit;
using OperationCanceledException = System.OperationCanceledException;

namespace HomeRms.Mobile.Android;

public sealed record HubAlert(string Id, string Severity, string Title, string Endpoint, string Detail);

/// <summary>
/// Polls the console's <c>GET /api/alerts</c> every 15 s while the activity is started (visible), using
/// the WebView's own session cookie, and raises a notification for each new unacknowledged CRITICAL
/// alert. It never runs in the background: there is no service, wake lock or WorkManager job, and
/// every failure (offline, signed out, hub stopped) is silent and simply retried on the next tick.
/// Alerts that already existed the first time a console is polled are recorded, not notified.
/// </summary>
public sealed class AlertPoller : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly HttpClient s_http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(4),
        AllowAutoRedirect = false,
        UseCookies = false,   // the Cookie header is set per request from the WebView's jar
        UseProxy = false,
    })
    { Timeout = TimeSpan.FromSeconds(8) };

    private readonly Context _context;
    private readonly HubAddress _hub;
    private readonly ISharedPreferences _prefs;
    private CancellationTokenSource? _cts;

    public AlertPoller(Context context, HubAddress hub)
    {
        _context = context;
        _hub = hub;
        _prefs = context.GetSharedPreferences(ConsoleStore.PrefsName, FileCreationMode.Private)!;
    }

    public HubAddress Hub => _hub;

    public static string SeenKey(HubAddress hub) => "seen_alerts|" + hub.BaseUrl;

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(ct), ct);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try { await PollOnceAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch { /* offline / signed out / hub restarting: try again next tick */ }
                await Task.Delay(Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var cookie = CookieManager.Instance?.GetCookie(_hub.BaseUrl);
        if (string.IsNullOrWhiteSpace(cookie) || !cookie.Contains("hrms_session=", StringComparison.Ordinal)) return;

        using var req = new HttpRequestMessage(HttpMethod.Get, _hub.BaseUrl + "/api/alerts");
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("X-HomeRms-Request", "1");
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var res = await s_http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return; // 401 = signed out; nothing to do until the user signs in again

        var alerts = Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var key = SeenKey(_hub);
        var firstRun = !_prefs.Contains(key);
        var seen = new HashSet<string>((_prefs.GetString(key, "") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        var fresh = firstRun
            ? []
            : alerts.Where(a => !seen.Contains(a.Id) && a.Severity.Equals("CRITICAL", StringComparison.OrdinalIgnoreCase)).ToList();

        // Remember exactly what the hub currently lists (it returns the newest 50), so the set stays bounded.
        _prefs.Edit()!.PutString(key, string.Join('\n', alerts.Select(a => a.Id)))!.Apply();

        if (fresh.Count > 0) AlertNotifier.Post(_context, _hub, fresh);
    }

    internal static List<HubAlert> Parse(string json)
    {
        var list = new List<HubAlert>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var arr = root.ValueKind == JsonValueKind.Array ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("alerts", out var a) && a.ValueKind == JsonValueKind.Array ? a
            : default;
        if (arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = Str(el, "id");
            if (string.IsNullOrEmpty(id)) continue;
            if (el.TryGetProperty("acknowledged", out var ack) && ack.ValueKind == JsonValueKind.True) { list.Add(new(id, "ACK", "", "", "")); continue; }
            list.Add(new HubAlert(id, Str(el, "severity"), Str(el, "title"), Str(el, "endpoint") is { Length: > 0 } ep ? ep : Str(el, "endpointName"), Str(el, "detail")));
        }
        return list;
    }

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        } : "";
}

public static class AlertNotifier
{
    public const string ChannelId = "homerms_critical_alerts";
    public const string ExtraFromAlert = "com.homerms.extra.FROM_ALERT";

    public static void EnsureChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var mgr = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        if (mgr is null) return;
        var channel = new NotificationChannel(ChannelId, context.GetString(Resource.String.notif_channel_name), NotificationImportance.High)
        {
            Description = context.GetString(Resource.String.notif_channel_desc),
            LightColor = unchecked((int)0xFFC6F432),
        };
        channel.EnableLights(true);
        mgr.CreateNotificationChannel(channel); // also refreshes the localized name/description
    }

    public static bool CanPost(Context context)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            context.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            return false;
        var mgr = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        return mgr?.AreNotificationsEnabled() ?? false;
    }

    public static void Post(Context context, HubAddress hub, IReadOnlyList<HubAlert> alerts)
    {
        if (!CanPost(context)) return;
        var mgr = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        if (mgr is null) return;

        var intent = new Intent(context, typeof(MainActivity))
            .SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop)
            .PutExtra(ExtraFromAlert, hub.BaseUrl);
        var pending = PendingIntent.GetActivity(context, 1, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        if (alerts.Count > 3)
        {
            var title = context.Resources!.GetQuantityString(Resource.Plurals.notif_summary_title, alerts.Count, alerts.Count);
            var body = context.GetString(Resource.String.notif_summary_body);
            mgr.Notify(("summary|" + hub.BaseUrl).GetHashCode(), CreateNotification(context, title, body, hub.Display, pending));
            return;
        }

        foreach (var a in alerts)
        {
            var title = Res.Fmt(context, Resource.String.notif_alert_title, string.IsNullOrWhiteSpace(a.Title) ? "Home RMS" : a.Title);
            var body = string.Join(" · ", new[] { a.Endpoint, a.Detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
            mgr.Notify((hub.BaseUrl + "|" + a.Id).GetHashCode(), CreateNotification(context, title, body, hub.Display, pending));
        }
    }

    private static Notification CreateNotification(Context context, string title, string body, string sub, PendingIntent? pending)
    {
#pragma warning disable CA1422 // pre-O constructor / priority are only used below API 26
        var b = NewBuilder(context);
        b.SetSmallIcon(Resource.Drawable.ic_stat_alert)
         .SetColor(unchecked((int)0xFFC6F432))
         .SetContentTitle(title)
         .SetContentText(body)
         .SetSubText(sub)
         .SetStyle(new Notification.BigTextStyle().BigText(body))
         .SetCategory(Notification.CategoryError)
         .SetVisibility(NotificationVisibility.Private)
         .SetAutoCancel(true)
         .SetShowWhen(true)
         .SetContentIntent(pending);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) b.SetPriority((int)NotificationPriority.High);
#pragma warning restore CA1422
        return b.Build()!;
    }

#pragma warning disable CA1422, CA1416
    private static Notification.Builder NewBuilder(Context context) =>
        OperatingSystem.IsAndroidVersionAtLeast(26) ? new Notification.Builder(context, ChannelId) : new Notification.Builder(context);
#pragma warning restore CA1422, CA1416
}
