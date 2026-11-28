using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Setup;

/// <summary>
/// Installer localization: English, or Hebrew with RightToLeft when Windows' display language is Hebrew
/// (override with <c>--lang he|en</c>). Static XAML texts are translated through the shared catalog once the
/// window has loaded; code-behind texts use <c>L.T</c>. The install path box stays left to right.
/// </summary>
internal static class SetupLocalizer
{
    public static void Initialize(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals("--lang", StringComparison.OrdinalIgnoreCase));
        L.SetLanguage(i >= 0 && i + 1 < args.Length ? args[i + 1] : null);
    }

    public static void Apply(Window window)
    {
        if (!L.IsHebrew) return;
        window.FlowDirection = FlowDirection.RightToLeft;
        window.Title = L.T(window.Title);
        Walk(window);
    }

    private static void Walk(DependencyObject node)
    {
        switch (node)
        {
            case TextBlock tb when tb.Inlines.Count <= 1 && !string.IsNullOrEmpty(tb.Text):
                tb.Text = L.T(tb.Text);
                break;
            case ContentControl { Content: string s } cc:
                cc.Content = L.T(s);
                break;
            case TextBox box:
                box.FlowDirection = FlowDirection.LeftToRight; // install path
                break;
            case Image img:
                img.FlowDirection = FlowDirection.LeftToRight;
                break;
        }
        if (node is FrameworkElement { ToolTip: string tip } fe) fe.ToolTip = L.T(tip);

        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d) Walk(d);
        if (node is Visual)
            for (var k = 0; k < VisualTreeHelper.GetChildrenCount(node); k++)
                Walk(VisualTreeHelper.GetChild(node, k));
    }
}
