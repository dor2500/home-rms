using HomeRms.Controller.Util;
using HomeRms.Shared.Protocol;
using Kind = HomeRms.Shared.Protocol.InputEvent.Types.Kind;

/// <summary>Remote-desktop input helpers: key-combo tables, held-key release and screen mapping (pure, no network).</summary>
internal static class RemoteInputChecks
{
    public static void Run(Action<bool, string> check)
    {
        // ---- "Keys" menu combos: every down has an up, in reverse order ----
        foreach (var combo in RemoteKeyCombos.All)
        {
            var events = RemoteKeyCombos.ToEvents(combo);
            var downs = events.TakeWhile(e => e.Kind == Kind.KeyDown).Select(e => e.KeyCode).ToList();
            var ups = events.Skip(downs.Count).ToList();
            var ok = combo.Keys.Length > 0
                     && downs.SequenceEqual(combo.Keys)
                     && ups.All(e => e.Kind == Kind.KeyUp)
                     && ups.Select(e => e.KeyCode).SequenceEqual(Enumerable.Reverse(combo.Keys));
            check(ok, $"key combo {combo.Label}: downs in order, matching ups in reverse order");

            // Feeding the combo through the tracker leaves nothing held.
            var t = new HeldInputTracker();
            foreach (var e in events) t.Track(e);
            check(!t.Any, $"key combo {combo.Label}: nothing stays held afterwards");
        }
        check(RemoteKeyCombos.All.Select(c => c.Label).Distinct().Count() == RemoteKeyCombos.All.Count, "key combo labels are unique");
        check(RemoteKeyCombos.All.Any(c => c.Label == "Ctrl+Shift+Esc") && RemoteKeyCombos.All.Any(c => c.Label == "PrintScreen")
              && !RemoteKeyCombos.All.Any(c => c.Keys.Contains(RemoteKeyCombos.VkControl) && c.Keys.Contains(RemoteKeyCombos.VkAlt) && c.Keys.Contains(0x2E)),
            "combo table: Ctrl+Shift+Esc and PrintScreen present, no Ctrl+Alt+Del (needs SendSAS as SYSTEM)");

        // ---- held input release ----
        var held = new HeldInputTracker();
        held.Track(new InputEvent { Kind = Kind.KeyDown, KeyCode = RemoteKeyCombos.VkControl });
        held.Track(new InputEvent { Kind = Kind.KeyDown, KeyCode = RemoteKeyCombos.VkShift });
        held.Track(new InputEvent { Kind = Kind.KeyDown, KeyCode = RemoteKeyCombos.VkShift }); // auto-repeat
        held.Track(new InputEvent { Kind = Kind.MouseMove, X = 100, Y = 200 });
        held.Track(new InputEvent { Kind = Kind.MouseDown, X = 300, Y = 400, Button = 1 });
        held.Track(new InputEvent { Kind = Kind.KeyDown, KeyCode = 0x41 });
        held.Track(new InputEvent { Kind = Kind.KeyUp, KeyCode = 0x41 });
        var release = held.ReleaseAll();
        check(release.Count == 3
              && release[0] is { Kind: Kind.MouseUp, Button: 1, X: 300, Y: 400 }
              && release[1] is { Kind: Kind.KeyUp, KeyCode: RemoteKeyCombos.VkShift }
              && release[2] is { Kind: Kind.KeyUp, KeyCode: RemoteKeyCombos.VkControl },
            "held input: button released at the last position, then keys in reverse press order (auto-repeat counted once, released keys dropped)");
        check(!held.Any && held.ReleaseAll().Count == 0, "held input: nothing left after a release");

        // ---- screen mapping ----
        check(RemoteScreenMath.TryMap(50, 50, 100, 100, 1920, 1080, out var cx, out var cy) && cx == 32767 && cy == 32767,
            $"screen mapping: centre of a letterboxed view -> 32767,32767 ({cx},{cy})");
        check(!RemoteScreenMath.TryMap(50, 2, 100, 100, 1920, 1080, out _, out _), "screen mapping: letterbox bar is outside the picture");
        check(!RemoteScreenMath.TryMap(10, 10, 100, 100, 0, 0, out var zx, out var zy) && zx == 0 && zy == 0,
            "screen mapping: unknown frame size (0x0) is refused instead of clicking at 0,0 via NaN");
        check(!RemoteScreenMath.TryMap(10, 10, 0, 100, 1920, 1080, out _, out _) && !RemoteScreenMath.TryMap(double.NaN, 1, 100, 100, 1920, 1080, out _, out _),
            "screen mapping: zero-size view / NaN point refused");
    }

    /// <summary>Settings-field parsing that does not depend on the Windows region, and the auto-lock choices.</summary>
    public static void RunSettings(Action<bool, string> check)
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "de-DE", "he-IL", "fr-FR" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
                var ok = UiParsing.TryParseDouble("85.5", out var a) && a == 85.5
                         && UiParsing.TryParseDouble("85,5", out var b) && b == 85.5
                         && UiParsing.TryParseDouble(" 90 ", out var c) && c == 90
                         && UiParsing.TryParseDouble("-3", out var d) && d == -3;
                check(ok, $"number fields ({culture}): '85.5' and '85,5' both parse as 85.5");
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
        check(!UiParsing.TryParseDouble("1.000,5", out _) && !UiParsing.TryParseDouble("", out _) && !UiParsing.TryParseDouble("abc", out _)
              && !UiParsing.TryParseDouble("NaN", out _) && !UiParsing.TryParseDouble("1e400", out _),
            "number fields: ambiguous separators, empty, text, NaN and overflow are rejected");

        check(AutoLockSetting.Choices.SequenceEqual([0, 5, 15, 30, 60, 120, 240]), "auto-lock choices: Off / 5 / 15 / 30 minutes / 1 / 2 / 4 hours");
        check(AutoLockSetting.Normalize(30) == 30 && AutoLockSetting.Normalize(0) == 0 && AutoLockSetting.Normalize(7) == AutoLockSetting.DefaultMinutes
              && AutoLockSetting.Normalize(-1) == AutoLockSetting.DefaultMinutes,
            "auto-lock: stored values outside the choices fall back to the 30-minute default");
        check(AutoLockSetting.Label(0) == "Off" && AutoLockSetting.Label(60) == "1 hour" && AutoLockSetting.Label(5) == "5 minutes" && AutoLockSetting.Label(240) == "4 hours"
              && AutoLockSetting.DefaultMinutes == 30 && SystemIdle.GetIdleTime() is not null, "auto-lock labels, 30 min default, system idle readable");

        // File manager recursive download guards
        const long gb = 1L << 30;
        check(!HomeRms.Controller.Views.FileManagerView.NeedsDownloadConfirmation(gb, 100)
              && HomeRms.Controller.Views.FileManagerView.NeedsDownloadConfirmation(3 * gb, 1)
              && HomeRms.Controller.Views.FileManagerView.NeedsDownloadConfirmation(0, 20_000)
              && HomeRms.Controller.Views.FileManagerView.MaxDownloadDepth == 32,
            "folder download: confirmation above 2 GB or 5,000 files, depth capped at 32");
    }
}
