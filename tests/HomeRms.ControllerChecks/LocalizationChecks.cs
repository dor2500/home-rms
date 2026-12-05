using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using HomeRms.Controller.Services;
using HomeRms.Shared.Localization;

/// <summary>
/// English / Hebrew catalog (HomeRms.Shared/Localization/*.he.json) and the WPF runtime translator:
/// every entry has a Hebrew value, no key is defined twice, {0}-style placeholders match, every
/// L.T("…") literal in the apps has an entry, and switching a live WPF tree he → en restores it exactly.
/// </summary>
internal static class LocalizationChecks
{
    private static readonly Regex Placeholder = new(@"\{(\d+)(?:[,:][^{}]*)?\}", RegexOptions.Compiled);
    private static readonly Regex HebrewLetter = new(@"[\u0590-\u05FF]", RegexOptions.Compiled);

    /// <summary>Strings deliberately left in English (product / theme names, technical labels).</summary>
    private static readonly HashSet<string> Untranslated = new(StringComparer.Ordinal)
    {
        "Home RMS", "PowerShell", "Windows Update", "Home Assistant", "GitHub Releases", "English", "Batch",
        "Wake-on-LAN", "Home RMS — Wake-on-LAN", "Linux / SSH", "bash (Linux)", "AutomaticDelayed",
        "Windows", // OS name (Home address-book group)
    };

    public static void Run(Action<bool, string> check)
    {
        var sources = L.CatalogSources().ToList();
        check(sources.Count >= 5, $"catalog files are embedded ({string.Join(", ", sources.Select(s => s.Name.Replace("HomeRms.Shared.Localization.", "")))})");

        // ---- duplicates (inside one file and across files) ----
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var dups = new List<string>();
        foreach (var (name, json) in sources)
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var key = reader.GetString()!;
                if (seen.TryGetValue(key, out var first)) dups.Add($"'{key}' ({first} / {name})");
                else seen[key] = name;
            }
        }
        check(dups.Count == 0, $"no duplicate catalog keys{(dups.Count == 0 ? "" : ": " + string.Join("; ", dups.Take(5)))}");

        var catalog = L.HebrewCatalog;
        check(catalog.Count == seen.Count, $"every catalog file parses ({catalog.Count} of {seen.Count} entries loaded)");

        var noHebrew = catalog.Where(kv => string.IsNullOrWhiteSpace(kv.Value) || !HebrewLetter.IsMatch(kv.Value)).Select(kv => kv.Key).ToList();
        check(noHebrew.Count == 0, $"every catalog key has a Hebrew value{(noHebrew.Count == 0 ? "" : ": " + string.Join("; ", noHebrew.Take(5)))}");

        static string Shape(string s) => string.Join(",", Placeholder.Matches(s).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        var badPh = catalog.Where(kv => Shape(kv.Key) != Shape(kv.Value)).Select(kv => kv.Key).ToList();
        check(badPh.Count == 0, $"format placeholders match between English and Hebrew{(badPh.Count == 0 ? "" : ": " + string.Join("; ", badPh.Take(5)))}");

        var badFormat = new List<string>();
        foreach (var (en, he) in catalog)
        {
            var n = Placeholder.Matches(en).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(-1).Max() + 1;
            if (n == 0) continue;
            var args = Enumerable.Range(0, n).Select(i => (object)i).ToArray();
            try { _ = string.Format(he, args); } catch (FormatException) { badFormat.Add(en); }
        }
        check(badFormat.Count == 0, $"every Hebrew format string is a valid composite format{(badFormat.Count == 0 ? "" : ": " + string.Join("; ", badFormat.Take(5)))}");

        // ---- API behaviour ----
        L.SetLanguage("he");
        check(L.T("Connect") == "התחבר" && L.T("No such string, stays English") == "No such string, stays English",
            "L.T translates known keys and falls back to English for missing ones");
        check(L.T("Connected · {0} ms", 12) == "מחובר · 12 ms", "L.T fills {0} placeholders in the Hebrew text");
        L.SetLanguage("en");
        check(L.T("Connect") == "Connect" && L.T("Connected · {0} ms", 12) == "Connected · 12 ms", "English is the source text");
        check(L.Normalize("he_IL.UTF-8") == "he" && L.Normalize("iw") == "he" && L.Normalize("en-GB") == "en" && L.Normalize("auto") is null && L.Normalize("fr") is null,
            "language names normalize (he_IL.UTF-8 / iw → he, en-GB → en, auto / unknown → follow the OS)");

        // ---- every L.T("…") literal in the apps has an entry ----
        var root = FindRepoRoot();
        if (root is null) { check(false, "repository root (HomeRms.sln) found for the source scan"); return; }
        var literal = new Regex(@"(?:\bL\.T|PromptLanguage\.T)\(\s*""((?:[^""\\]|\\.)*)""|\bL\.In\(\s*[\w.]+\s*,\s*""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var used = 0;
        foreach (var app in new[] { "HomeRms.Controller", "HomeRms.Agent", "HomeRms.Controller.Mac", "HomeRms.Agent.Linux", "HomeRms.Controller.Setup", "HomeRms.Agent.Setup", "HomeRms.Setup.Common" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", app), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                foreach (Match m in literal.Matches(File.ReadAllText(file)))
                {
                    var key = Unescape(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                    used++;
                    if (!catalog.ContainsKey(key) && !Untranslated.Contains(key)) missing.Add($"{app}: {key}");
                }
            }
        }
        check(missing.Count == 0, $"all {used} L.T(...) strings in the apps have a Hebrew entry{(missing.Count == 0 ? "" : $" ({missing.Count} missing: " + string.Join(" | ", missing.Take(6)) + ")")}");

        // ---- WPF: he → en restores the original texts; bound values are left alone ----
        Exception? uiError = null;
        var results = new List<(bool, string)>();
        var t = new Thread(() =>
        {
            try { results.AddRange(RunWpfSwitch()); }
            catch (Exception ex) { uiError = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        foreach (var (ok, what) in results) check(ok, what);
        check(uiError is null, $"WPF language switch ran without exceptions{(uiError is null ? "" : ": " + uiError.Message)}");
        L.SetLanguage("en");
    }

    private static IEnumerable<(bool, string)> RunWpfSwitch()
    {
        var button = new Button { Content = "Connect" };
        var title = new TextBlock { Text = "Remote desktop" };
        var bound = new TextBlock { DataContext = new { Name = "Connect" } };
        bound.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
        var search = new TextBox { Tag = "Filter lines", Text = "192.168.1.20" };
        var tab = new TabItem { Header = "Services", ToolTip = "Clear the console", Content = new TextBlock { Text = "No such string" } };
        var grid = new DataGrid();
        grid.Columns.Add(new DataGridTextColumn { Header = "Name" });
        var shell = new TextBox { Name = "ShellOutput", Text = "PS C:\\>" };
        var panel = new StackPanel();
        foreach (UIElement e in new UIElement[] { button, title, bound, search, new TabControl { Items = { tab } }, grid, shell }) panel.Children.Add(e);
        var window = new Window { Title = "Home RMS — Confirm", Content = panel, Width = 400, Height = 300, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
        window.Show();
        DoEvents(); // bindings and Loaded handlers run on the dispatcher

        LocalizationService.Apply(window, "he");
        DoEvents();
        yield return (window.FlowDirection == FlowDirection.RightToLeft, "Hebrew: the window flows right to left");
        yield return ((string)button.Content == "התחבר" && title.Text == "שולחן עבודה מרוחק" && (string)tab.Header == "שירותים"
                      && (string)tab.ToolTip == "נקה את הקונסולה" && (string)grid.Columns[0].Header == "שם" && (string)search.Tag == "סנן שורות"
                      && window.Title == "Home RMS — אישור",
            "Hebrew: Content, Text, Header, ToolTip, DataGrid header, placeholder and window title are translated");
        yield return (bound.Text == "Connect" && System.Windows.Data.BindingOperations.IsDataBound(bound, TextBlock.TextProperty),
            $"Hebrew: data-bound text is not overwritten (binding kept; text='{bound.Text}' bound={System.Windows.Data.BindingOperations.IsDataBound(bound, TextBlock.TextProperty)})");
        yield return (search.Text == "192.168.1.20" && shell.FlowDirection == FlowDirection.LeftToRight,
            "Hebrew: input values are untouched and technical boxes stay left to right");

        // Elements built in code after the switch are translated when they load
        var late = new Button { Content = new StackPanel { Children = { new TextBlock { Text = "Device Specifications" } } }, ToolTip = "Refresh" };
        panel.Children.Add(late);
        DoEvents();
        var lateText = ((TextBlock)((StackPanel)late.Content).Children[0]).Text;
        yield return (lateText == "מפרט המכשיר" && (string)late.ToolTip == "רענן", $"Hebrew: views built in code after the switch are translated on load ({lateText})");

        // Text set by code-behind while Hebrew is active (already translated through L.T)
        title.Text = L.T("Stop viewing");
        LocalizationService.Apply(window, "en");
        DoEvents();
        yield return (window.FlowDirection == FlowDirection.LeftToRight, "English: the window flows left to right again");
        yield return ((string)button.Content == "Connect" && (string)tab.Header == "Services" && (string)tab.ToolTip == "Clear the console"
                      && (string)grid.Columns[0].Header == "Name" && (string)search.Tag == "Filter lines" && window.Title == "Home RMS — Confirm",
            "he → en restores every original English text");
        yield return (title.Text == "Stop viewing", "he → en maps text produced by L.T in Hebrew back to English");
        yield return (((TextBlock)tab.Content).Text == "No such string", "strings without a catalog entry are left as they are");

        LocalizationService.Apply(window, "he");
        var again = (string)button.Content == "התחבר" && (string)grid.Columns[0].Header == "שם";
        LocalizationService.Apply(window, "en");
        yield return (again && (string)button.Content == "Connect", "switching he → en → he → en is stable");
        window.Close();
    }

    private static void DoEvents()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static string Unescape(string s) =>
        Regex.Replace(Regex.Replace(s, @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()),
            @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "r" => "\r", "t" => "\t", "0" => "\0", var c => c });

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HomeRms.sln"))) return dir.FullName;
        return null;
    }
}
