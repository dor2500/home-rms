using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>
/// "Aurora Glass" in-app message dialog: a frosted card centred over its owner that replaces the native
/// Windows MessageBox (see <see cref="Services.RtlMessageBox"/>, which keeps the MessageBox-style API).
/// Severity icon per <see cref="MessageBoxImage"/>, right-to-left layout while the UI is in Hebrew,
/// Enter = default button, Esc = Cancel / No / OK, Ctrl+C copies the message, and the header drags the dialog.
/// </summary>
public sealed class AuroraDialog : Window
{
    private MessageBoxResult _result;
    private readonly MessageBoxResult _escapeResult;
    private readonly string _caption;
    private readonly string _message;

    private AuroraDialog(Window? owner, string message, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        _caption = string.IsNullOrWhiteSpace(caption) ? "Home RMS" : caption;
        _message = message ?? "";
        Title = _caption;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = owner is null;
        Topmost = owner is null;
        FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 13;
        UseLayoutRounding = true;

        if (owner is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        var (tone, glyph) = image switch
        {
            MessageBoxImage.Error => ("DangerBrush", "GeoXCircle"),           // also Hand / Stop
            MessageBoxImage.Warning => ("WarnBrush", "GeoAlert"),             // also Exclamation
            MessageBoxImage.Question => ("AccentBrush", "GeoQuestion"),
            MessageBoxImage.Information => ("InfoBrush", "GeoInfo"),          // also Asterisk
            _ => ("AccentBrush", "GeoHub"),
        };

        // ---- Card ----
        var card = new Border
        {
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(26, 22, 26, 20),
            Margin = new Thickness(28, 20, 28, 36), // room for the soft shadow inside the layered window
            MinWidth = 380,
            MaxWidth = 560,
        };
        card.SetResourceReference(Border.BackgroundProperty, "OverlayBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        card.SetResourceReference(EffectProperty, "ShadowOverlay");

        var root = new DockPanel();
        card.Child = root;

        // Header: severity badge + caption (drag handle)
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { DragMove(); } catch { } };
        var badge = new Grid { Width = 40, Height = 40, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        var badgeBg = new Border { CornerRadius = new CornerRadius(13), Opacity = 0.16 };
        badgeBg.SetResourceReference(Border.BackgroundProperty, tone);
        var badgeRing = new Border { CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(1), Opacity = 0.45 };
        badgeRing.SetResourceReference(Border.BorderBrushProperty, tone);
        var icon = new Path
        {
            Width = 19, Height = 19, Stretch = Stretch.Uniform, StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(Shape.StrokeProperty, tone);
        icon.SetResourceReference(Path.DataProperty, glyph);
        badge.Children.Add(badgeBg);
        badge.Children.Add(badgeRing);
        badge.Children.Add(icon);
        DockPanel.SetDock(badge, Dock.Left);
        header.Children.Add(badge);

        var title = new TextBlock
        {
            Text = _caption, FontSize = 17, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 440,
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        header.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Buttons
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        DockPanel.SetDock(buttonRow, Dock.Bottom);
        root.Children.Add(buttonRow);

        var choices = buttons switch
        {
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK },
        };
        var primary = choices.Contains(defaultResult) ? defaultResult : choices[0];
        _escapeResult = choices.Contains(MessageBoxResult.Cancel) ? MessageBoxResult.Cancel
            : choices.Contains(MessageBoxResult.No) ? MessageBoxResult.No
            : MessageBoxResult.OK;
        _result = _escapeResult;

        // A destructive question (warning / error with Yes) keeps "Yes" quiet when "No" is the default.
        Button? focusTarget = null;
        foreach (var choice in choices)
        {
            var isPrimary = choice == primary;
            var b = new Button
            {
                Content = choice switch
                {
                    MessageBoxResult.Yes => L.T("Yes"),
                    MessageBoxResult.No => L.T("No"),
                    MessageBoxResult.Cancel => L.T("Cancel"),
                    _ => L.T("OK"),
                },
                MinWidth = 96,
                Height = 38,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = isPrimary,
                IsCancel = choice == _escapeResult && choices.Length > 1,
            };
            var styleKey = isPrimary
                ? (choice == MessageBoxResult.Yes && image is MessageBoxImage.Warning or MessageBoxImage.Error ? "DangerButton" : "PrimaryButton")
                : "GhostButton";
            b.SetResourceReference(StyleProperty, styleKey);
            var captured = choice;
            b.Click += (_, _) => Close(captured);
            buttonRow.Children.Add(b);
            if (isPrimary) focusTarget = b;
        }

        // Message (scrolls when long; selectable through Ctrl+C)
        var text = new TextBlock { Text = _message, TextWrapping = TextWrapping.Wrap, LineHeight = 20, MaxWidth = 470 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var scroll = new ScrollViewer
        {
            Content = text,
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(54, 0, 0, 0),
        };
        root.Children.Add(scroll);

        Content = card;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(_escapeResult); e.Handled = true; }
            else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                try { Clipboard.SetText($"{_caption}\r\n\r\n{_message}"); } catch { }
                e.Handled = true;
            }
        };

        Loaded += (_, _) =>
        {
            focusTarget?.Focus();
            if (!SystemParameters.ClientAreaAnimation) return;
            // 180 ms fade + rise
            var t = new TranslateTransform(0, 10);
            card.RenderTransform = t;
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        };
    }

    private void Close(MessageBoxResult result)
    {
        _result = result;
        try { DialogResult = result is MessageBoxResult.OK or MessageBoxResult.Yes; }
        catch (InvalidOperationException) { Close(); }
    }

    /// <summary>Shows the dialog modally and returns the clicked button (Esc maps to Cancel / No / OK).</summary>
    public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var app = Application.Current;
        if (app is null) return MessageBoxResult.None;
        if (!app.Dispatcher.CheckAccess())
            return app.Dispatcher.Invoke(() => Show(owner, message, caption, buttons, image, defaultResult));

        owner ??= ResolveOwner();
        var dialog = new AuroraDialog(owner, message, caption, buttons, image, defaultResult);
        dialog.ShowDialog();
        return dialog._result;
    }

    /// <summary>The active, visible window of the app (falls back to the main window), or null to centre on screen.</summary>
    private static Window? ResolveOwner()
    {
        var app = Application.Current;
        var active = app?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not AuroraDialog);
        if (active is not null) return active;
        return app?.MainWindow is { IsVisible: true, IsLoaded: true } main ? main : null;
    }
}
