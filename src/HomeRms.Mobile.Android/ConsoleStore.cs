using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Webkit;

namespace HomeRms.Mobile.Android;

public sealed record SavedConsole(HubAddress Address, long LastUsedMs);

/// <summary>
/// Consoles this phone has connected to. Only addresses are stored (private SharedPreferences, excluded
/// from backups); the hub session itself is the WebView's HttpOnly <c>hrms_session</c> cookie.
/// </summary>
public sealed class ConsoleStore
{
    public const string PrefsName = "homerms_prefs";
    private const string KeyConsoles = "consoles";
    private const string KeyLast = "last_console";
    private const string KeyLegacyHub = "hub_url"; // written by the first version of the app

    private readonly ISharedPreferences _prefs;

    public ConsoleStore(Context context)
    {
        _prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
        MigrateLegacy();
    }

    public ISharedPreferences Prefs => _prefs;

    public IReadOnlyList<SavedConsole> All()
    {
        var list = new List<SavedConsole>();
        var json = _prefs.GetString(KeyConsoles, null);
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var url = el.TryGetProperty("url", out var u) ? u.GetString() : null;
                var at = el.TryGetProperty("lastUsed", out var t) && t.TryGetInt64(out var v) ? v : 0;
                if (HubAddress.TryParse(url, out var a) && list.All(x => !x.Address.Equals(a)))
                    list.Add(new SavedConsole(a!, at));
            }
        }
        catch (JsonException) { /* corrupt prefs: start over rather than crash */ }
        return list.OrderByDescending(c => c.LastUsedMs).ToList();
    }

    public HubAddress? Last =>
        HubAddress.TryParse(_prefs.GetString(KeyLast, null), out var a) && All().Any(c => c.Address.Equals(a)) ? a : null;

    public void Touch(HubAddress address)
    {
        var list = All().Where(c => !c.Address.Equals(address)).ToList();
        list.Insert(0, new SavedConsole(address, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Save(list.Take(20));
        _prefs.Edit()!.PutString(KeyLast, address.BaseUrl)!.Apply();
    }

    /// <summary>Removes the console, its alert bookkeeping and its session cookie.</summary>
    public void Forget(HubAddress address)
    {
        Save(All().Where(c => !c.Address.Equals(address)));
        var edit = _prefs.Edit()!;
        if (_prefs.GetString(KeyLast, null) is { } last && HubAddress.TryParse(last, out var l) && l!.Equals(address))
            edit.Remove(KeyLast);
        edit.Remove(AlertPoller.SeenKey(address));
        edit.Apply();

        var cookies = CookieManager.Instance;
        if (cookies is not null)
        {
            cookies.SetCookie(address.BaseUrl, "hrms_session=; Path=/; Max-Age=0");
            cookies.SetCookie(address.BaseUrl, "hrms_lang=; Path=/; Max-Age=0");
            cookies.Flush();
        }
    }

    private void Save(IEnumerable<SavedConsole> consoles)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var c in consoles)
            {
                w.WriteStartObject();
                w.WriteString("url", c.Address.BaseUrl);
                w.WriteNumber("lastUsed", c.LastUsedMs);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        _prefs.Edit()!.PutString(KeyConsoles, Encoding.UTF8.GetString(ms.ToArray()))!.Apply();
    }

    private void MigrateLegacy()
    {
        var legacy = _prefs.GetString(KeyLegacyHub, null);
        if (legacy is null) return;
        _prefs.Edit()!.Remove(KeyLegacyHub)!.Apply();
        if (HubAddress.TryParse(legacy, out var a)) Touch(a!);
    }
}
