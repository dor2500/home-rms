using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Services;

/// <summary>
/// Runtime English / Hebrew (עברית) localization of the WPF controller.
/// <para>
/// XAML keeps its English literals; this service walks the element tree and swaps the
/// user-visible text properties (Text, Content, Header, ToolTip, search-box placeholders,
/// DataGrid / GridView column headers, window titles) through the shared catalog in
/// <see cref="L"/>. Elements that appear later (templates, tab pages, context menus, popups,
/// dialogs) are translated as they load or are first laid out, via class-wide Loaded / SizeChanged handlers.
/// </para>
/// The English original of every swapped value is remembered per element, so switching back
/// to English restores the exact text; text that code-behind already produced through
/// <c>L.T</c> is mapped back through the catalog's reverse lookup.
/// Technical surfaces (screen, terminal, hosts editor, logs, input boxes, images) stay LeftToRight.
/// </summary>
public static class LocalizationService
{
    public const string English = L.English;
    public const string Hebrew = L.Hebrew;

    public static string CurrentLanguage => L.Language;
    public static bool IsHebrew => L.IsHebrew;

    /// <summary>Elements that always stay LeftToRight (remote screen, terminal, raw hosts editor, live console).</summary>
    private static readonly HashSet<string> LtrNames = new(StringComparer.Ordinal)
    {
        "ScreenImage", "ShellOutput", "RawHostsBox", "ConsoleList", "ShellInputBox", "DeployOutputBox",
        "LogBox", "OutputBox", "EditorBox", "BodyBox", "ScriptBodyBox", "ScreenHost", "ScreenViewbox",
    };

    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, string>> Originals = new();
    private static readonly ConditionalWeakTable<DataGridColumn, string> ColumnOriginals = new();
    private static readonly ConditionalWeakTable<GridViewColumn, string> GridColumnOriginals = new();
    private static bool _hooked;
    private static bool _everTranslated;

    /// <summary>"en" / "he" preference → the language actually used ("auto" / unknown follows Windows).</summary>
    public static string Normalize(string? lang) => L.Resolve(lang);

    /// <summary>Activates <paramref name="lang"/> and (re)translates every open window.</summary>
    public static void Apply(Window window, string? lang)
    {
        HookLoaded();
        L.SetLanguage(lang);
        if (L.IsHebrew) _everTranslated = true;
        var windows = Application.Current?.Windows.OfType<Window>().ToList() ?? [];
        if (!windows.Contains(window)) windows.Add(window);
        foreach (var w in windows) ApplyTo(w);
    }

    /// <summary>Translates one window (and its whole tree) to the active language.</summary>
    public static void ApplyTo(Window window)
    {
        if (!_everTranslated && !L.IsHebrew) return;
        window.FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        TranslateTree(window);
    }

    /// <summary>Translates an element subtree (used for views built in code after the window loaded).</summary>
    public static void TranslateTree(DependencyObject root)
    {
        if (!_everTranslated && !L.IsHebrew) return;
        var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        Walk(root, seen);
    }

    private static void HookLoaded()
    {
        if (_hooked) return;
        _hooked = true;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnElementLoaded), handledEventsToo: true);
        // Loaded is only broadcast to elements with instance handlers, so views built in code (cards, rows,
        // tab pages) are caught when they are first laid out instead: SizeChanged is raised on each element.
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.SizeChangedEvent,
            new SizeChangedEventHandler((s, e) => { if (e.PreviousSize == default || (e.WidthChanged && s is not Window)) OnElementLoaded(s, e); }), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((s, _) => { if (s is DependencyObject d) TranslateTree(d); }), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((s, _) => { if (s is ToolTip t) TranslateNode(t); }), handledEventsToo: true);
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (!_everTranslated && !L.IsHebrew) return;
        if (sender is Window w)
        {
            w.FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            TranslateTree(w);
            return;
        }
        if (sender is DependencyObject d)
        {
            TranslateNode(d);
            // Inline runs and column headers are not FrameworkElements: handle them with their owner.
            foreach (var child in LogicalTreeHelper.GetChildren(d).Cast<object>().ToList())
                if (child is FrameworkContentElement fce) TranslateTree(fce);
        }
    }

    private static void Walk(DependencyObject node, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(node)) return;
        TranslateNode(node);

        // Snapshot: translating a child can rebuild its parent's logical children (Text → Inlines, Content).
        foreach (var child in LogicalTreeHelper.GetChildren(node).Cast<object>().ToList())
            if (child is DependencyObject dep) Walk(dep, seen);

        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            var kids = new List<DependencyObject>();
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) kids.Add(VisualTreeHelper.GetChild(node, i));
            foreach (var k in kids) Walk(k, seen);
        }

        // Context menus and tooltips that are elements live outside the tree until opened.
        if (node is FrameworkElement fe)
        {
            if (fe.ContextMenu is { } cm) Walk(cm, seen);
            if (fe.ToolTip is DependencyObject tip) Walk(tip, seen);
        }
    }

    /// <summary>Translates the text properties of a single node (no recursion).</summary>
    public static void TranslateNode(DependencyObject node)
    {
        switch (node)
        {
            case TextBlock tb:
                // A TextBlock built from several inlines is handled run by run (its Text is a concatenation).
                if (tb.Inlines.Count <= 1) Swap(tb, TextBlock.TextProperty);
                ApplyLatinDirection(tb);
                break;
            case Run run:
                // A lone run IS its TextBlock's Text (handled above; touching it would drop a Text binding).
                if (run.Parent is TextBlock { Inlines.Count: <= 1 }) break;
                if (run.Parent is TextBlock owner && DependencyPropertyHelper.GetValueSource(owner, TextBlock.TextProperty).IsExpression) break;
                Swap(run, Run.TextProperty);
                break;
            case HeaderedContentControl hcc:
                Swap(hcc, HeaderedContentControl.HeaderProperty);
                Swap(hcc, ContentControl.ContentProperty);
                break;
            case HeaderedItemsControl hic:
                Swap(hic, HeaderedItemsControl.HeaderProperty);
                break;
            case Window win:
                Swap(win, Window.TitleProperty);
                break;
            case ContentControl cc:
                Swap(cc, ContentControl.ContentProperty);
                break;
        }

        if (node is TextBox or PasswordBox or ComboBox)
        {
            // Search boxes show their Tag as a placeholder hint.
            if (node is TextBox && ((FrameworkElement)node).Tag is string)
                Swap(node, FrameworkElement.TagProperty);
            else if (node is TextBox or PasswordBox && node is FrameworkElement input)
                input.FlowDirection = FlowDirection.LeftToRight; // hosts, IPs, paths, codes, scripts
        }

        if (node is FrameworkElement fe)
        {
            Swap(fe, FrameworkElement.ToolTipProperty);
            if (fe is Image || (fe.Name.Length > 0 && LtrNames.Contains(fe.Name)))
                fe.FlowDirection = FlowDirection.LeftToRight;
        }
        else if (node is FrameworkContentElement fce)
        {
            Swap(fce, FrameworkContentElement.ToolTipProperty);
        }

        if (node is DataGrid grid)
        {
            foreach (var col in grid.Columns.ToList())
            {
                if (col.Header is not string h) continue;
                if (!ColumnOriginals.TryGetValue(col, out var orig) || (h != orig && h != L.In(Hebrew, orig)))
                {
                    orig = ToEnglish(h);
                    ColumnOriginals.AddOrUpdate(col, orig);
                }
                col.Header = L.T(orig);
            }
        }
        else if (node is ListView { View: GridView gv })
        {
            foreach (var col in gv.Columns.ToList())
            {
                if (col.Header is not string h) continue;
                if (!GridColumnOriginals.TryGetValue(col, out var orig) || (h != orig && h != L.In(Hebrew, orig)))
                {
                    orig = ToEnglish(h);
                    GridColumnOriginals.AddOrUpdate(col, orig);
                }
                col.Header = L.T(orig);
            }
        }
    }

    private static readonly ConditionalWeakTable<TextBlock, object> LatinLtr = new();
    private static readonly ConditionalWeakTable<TextBlock, EventHandler> Watched = new();
    private static readonly System.ComponentModel.DependencyPropertyDescriptor? TextDescriptor =
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
    private static readonly EventHandler TextWatcher = (s, _) => { if (s is TextBlock t && (_everTranslated || L.IsHebrew)) ApplyLatinDirection(t); };

    /// <summary>
    /// In Hebrew, a TextBlock whose text has no Hebrew letters ("0 ms", "CPU 12%", an English log line, a host
    /// name) is laid out left to right so numbers, units and punctuation keep their order; its alignment is
    /// mirrored so it still sits where an RTL text would. Undone in English or once the text turns Hebrew.
    /// </summary>
    private static void ApplyLatinDirection(TextBlock tb)
    {
        var text = tb.Text;
        var marked = LatinLtr.TryGetValue(tb, out var stored);
        var wantLtr = L.IsRightToLeft && (marked || tb.FlowDirection == FlowDirection.RightToLeft) && !string.IsNullOrEmpty(text) && !HasHebrew(text) && text.Any(char.IsLetterOrDigit);
        if (!Watched.TryGetValue(tb, out _) && !DependencyPropertyHelper.GetValueSource(tb, TextBlock.TextProperty).IsExpression)
        {
            // Code-behind rewrites status texts: re-check the direction whenever the text changes.
            Watched.AddOrUpdate(tb, TextWatcher);
            TextDescriptor?.AddValueChanged(tb, TextWatcher);
        }
        if (wantLtr && !marked)
        {
            LatinLtr.AddOrUpdate(tb, tb.ReadLocalValue(TextBlock.TextAlignmentProperty));
            tb.FlowDirection = FlowDirection.LeftToRight;
            tb.TextAlignment = tb.TextAlignment switch
            {
                TextAlignment.Left => TextAlignment.Right,
                TextAlignment.Right => TextAlignment.Left,
                var a => a,
            };
        }
        else if (!wantLtr && marked)
        {
            LatinLtr.Remove(tb);
            tb.ClearValue(FrameworkElement.FlowDirectionProperty);
            if (stored == DependencyProperty.UnsetValue) tb.ClearValue(TextBlock.TextAlignmentProperty);
            else tb.TextAlignment = (TextAlignment)stored!;
        }
    }

    private static bool HasHebrew(string s)
    {
        foreach (var c in s) if (c is >= '\u0590' and <= '\u05FF') return true;
        return false;
    }

    /// <summary>The English source of <paramref name="text"/> (itself, or the reverse lookup of a Hebrew value).</summary>
    private static string ToEnglish(string text) => L.TryGetEnglish(text, out var en) ? en : text;

    private static void Swap(DependencyObject obj, DependencyProperty prop)
    {
        if (obj.GetValue(prop) is not string current || current.Length == 0) return;

        // Never replace bindings / template bindings with a local value (that would break live data).
        var source = DependencyPropertyHelper.GetValueSource(obj, prop);
        if (source.IsExpression || source.BaseValueSource is BaseValueSource.Inherited or BaseValueSource.Default) return;

        var originals = Originals.GetOrCreateValue(obj);
        string english;
        if (originals.TryGetValue(prop, out var orig) && (current == orig || current == L.In(Hebrew, orig)))
            english = orig;                       // still the text we translated earlier
        else
            english = ToEnglish(current);          // new text (from XAML or code-behind, either language)

        var target = L.T(english);
        if (english != target || originals.ContainsKey(prop)) originals[prop] = english;
        if (!string.Equals(current, target, StringComparison.Ordinal))
            obj.SetValue(prop, target);
    }
}
