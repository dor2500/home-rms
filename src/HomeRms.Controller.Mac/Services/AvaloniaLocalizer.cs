using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Mac.Services;

/// <summary>
/// English / Hebrew localization for the Avalonia controller: walks the logical tree and swaps
/// Text, Content, Header, ToolTip.Tip, Watermark and Title through the shared catalog (<see cref="L"/>),
/// sets FlowDirection, and keeps technical surfaces (screen, shell, input boxes) left to right.
/// English originals are remembered per element, so switching back restores them exactly.
/// </summary>
public static class AvaloniaLocalizer
{
    public const string PreferenceApp = "controller-mac";

    private static readonly ConditionalWeakTable<AvaloniaObject, Dictionary<AvaloniaProperty, string>> Originals = new();

    private static readonly HashSet<string> LtrNames = new(StringComparer.Ordinal)
    {
        "ScreenImage", "ShellOutput", "DeployOutputBox", "ShellInputBox",
    };

    public static void Apply(Window window)
    {
        window.FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Walk(window);
    }

    public static void Walk(ILogical node)
    {
        if (node is AvaloniaObject ao) TranslateNode(ao);
        foreach (var child in node.LogicalChildren.ToList())
            Walk(child);
        if (node is Control { ContextMenu: { } cm }) Walk(cm);
    }

    private static void TranslateNode(AvaloniaObject node)
    {
        switch (node)
        {
            case TextBlock tb:
                if (tb.Inlines is null || tb.Inlines.Count <= 1) Swap(tb, TextBlock.TextProperty);
                break;
            case Run run when run.Parent is not TextBlock { Inlines.Count: <= 1 }:
                Swap(run, Run.TextProperty);
                break;
            case HeaderedContentControl hcc:
                Swap(hcc, HeaderedContentControl.HeaderProperty);
                Swap(hcc, ContentControl.ContentProperty);
                break;
            case MenuItem mi:
                Swap(mi, HeaderedSelectingItemsControl.HeaderProperty);
                break;
            case Window w:
                Swap(w, Window.TitleProperty);
                break;
            case ContentControl cc:
                Swap(cc, ContentControl.ContentProperty);
                break;
            case TextBox box:
                Swap(box, TextBox.WatermarkProperty);
                break;
        }

        if (node is Control c)
        {
            Swap(c, ToolTip.TipProperty);
            if (c is TextBox or Image || (c.Name is { Length: > 0 } n && LtrNames.Contains(n)))
                c.FlowDirection = FlowDirection.LeftToRight;
        }
    }

    private static void Swap(AvaloniaObject obj, AvaloniaProperty prop)
    {
        if (obj.GetValue(prop) is not string current || current.Length == 0) return;
        if (obj.IsSet(prop) is false) return;               // default / inherited
        var originals = Originals.GetOrCreateValue(obj);
        string english;
        if (originals.TryGetValue(prop, out var orig) && (current == orig || current == L.In(L.Hebrew, orig)))
            english = orig;
        else
            english = L.TryGetEnglish(current, out var en) ? en : current;
        var target = L.T(english);
        if (english != target || originals.ContainsKey(prop)) originals[prop] = english;
        if (!string.Equals(current, target, StringComparison.Ordinal))
            obj.SetValue(prop, target);
    }
}
