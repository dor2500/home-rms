using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.OS;
using Android.Runtime;
using Java.Util;

namespace HomeRms.Mobile.Android;

/// <summary>
/// In-app language override: "" (follow the device), "en" or "he".
/// Android 13+: uses the platform per-app language (LocaleManager), which also shows up in system
/// Settings &gt; App languages. Older versions: stored in prefs and applied in AttachBaseContext.
/// </summary>
public static class AppLocale
{
    private const string Key = "app_lang";

    public static readonly string[] Choices = ["", "en", "he"];

    public static string GetOverride(Context context)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var locales = GetLocaleManager(context)?.ApplicationLocales;
            if (locales is null || locales.IsEmpty) return "";
            return Normalize(locales.Get(0)?.Language);
        }
        return context.GetSharedPreferences(ConsoleStore.PrefsName, FileCreationMode.Private)!.GetString(Key, "") ?? "";
    }

    /// <summary>Applies the override; the activity is recreated with the new language.</summary>
    public static void SetOverride(Activity activity, string tag)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var lm = GetLocaleManager(activity);
            if (lm is not null)
            {
                // The platform recreates the activity itself when the app locale changes.
                lm.ApplicationLocales = tag.Length == 0 ? LocaleList.EmptyLocaleList : LocaleList.ForLanguageTags(tag);
                return;
            }
        }
        activity.GetSharedPreferences(ConsoleStore.PrefsName, FileCreationMode.Private)!.Edit()!.PutString(Key, tag)!.Commit();
        activity.Recreate();
    }

    /// <summary>For Activity.AttachBaseContext on Android 12 and older.</summary>
    public static Context Wrap(Context baseContext)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) return baseContext;
        var tag = baseContext.GetSharedPreferences(ConsoleStore.PrefsName, FileCreationMode.Private)?.GetString(Key, "") ?? "";
        if (tag.Length == 0) return baseContext;

        var locale = Locale.ForLanguageTag(tag)!;
        Locale.Default = locale;
        var config = new Configuration(baseContext.Resources!.Configuration);
        config.SetLocale(locale);
        config.SetLayoutDirection(locale);
        return baseContext.CreateConfigurationContext(config) ?? baseContext;
    }

    /// <summary>
    /// Creating the first WebView resets the activity's resources to the system locale on Android 7-12
    /// (a long-standing platform bug). Call this right after constructing it.
    /// </summary>
    public static void ReapplyAfterWebView(Context context)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        var tag = GetOverride(context);
        if (tag.Length == 0) return;
        var res = context.Resources!;
        var config = new Configuration(res.Configuration);
        var locale = Locale.ForLanguageTag(tag)!;
        config.SetLocale(locale);
        config.SetLayoutDirection(locale);
#pragma warning disable CA1422 // the only way to patch resources in place on old versions
        res.UpdateConfiguration(config, res.DisplayMetrics);
#pragma warning restore CA1422
    }

    /// <summary>The language the UI is actually showing ("en" or "he"), for the web console hint.</summary>
    public static string Effective(Context context)
    {
        var lang = context.Resources?.Configuration?.Locales?.Get(0)?.Language;
        return Normalize(lang) is "he" ? "he" : "en";
    }

    public static bool IsRtl(Context context) => Effective(context) == "he";

    private static string Normalize(string? lang) => lang switch
    {
        "iw" or "he" => "he",
        "en" => "en",
        null or "" => "",
        _ => lang,
    };

    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private static LocaleManager? GetLocaleManager(Context context) =>
        context.GetSystemService(Context.LocaleService)?.JavaCast<LocaleManager>();
}
