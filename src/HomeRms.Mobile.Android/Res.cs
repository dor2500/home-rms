using Android.Content;

namespace HomeRms.Mobile.Android;

/// <summary>Formats Android string resources with .NET values (strings and ints become Java objects).</summary>
public static class Res
{
    public static string Fmt(Context context, int id, params object[] args) =>
        context.GetString(id, args.Select(ToJava).ToArray());

    private static Java.Lang.Object ToJava(object value) => value switch
    {
        int i => Java.Lang.Integer.ValueOf(i)!,
        long l => Java.Lang.Long.ValueOf(l)!,
        Java.Lang.Object o => o,
        _ => new Java.Lang.String(value.ToString() ?? ""),
    };
}
