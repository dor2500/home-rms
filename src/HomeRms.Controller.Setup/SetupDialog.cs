using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Setup;

/// <summary>
/// Aurora Glass message box for the setup wizard (same look as the Controller's in-app dialog): glass card,
/// severity badge, Enter = default button, Esc = No / OK, right-to-left in Hebrew, centred on its owner.
/// </summary>
public sealed class SetupDialog : Window
{
    private MessageBoxResult _result;

    private SetupDialog(string message, string caption, MessageBoxButton buttons, MessageBoxImage icon)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = Application.Current?.MainWindow is not { IsVisible: true };
        Title = caption;
        FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;

        var tone = icon switch
        {
            MessageBoxImage.Error => Color.FromRgb(0xFB, 0x71, 0x85),
            MessageBoxImage.Warning => Color.FromRgb(0xFB, 0xBF, 0x24),
            MessageBoxImage.Question => Color.FromRgb(0x2D, 0xD4, 0xBF),
            _ => Color.FromRgb(0x38, 0xBD, 0xF8),
        };
        var glyph = icon switch { MessageBoxImage.Error => "✕", MessageBoxImage.Warning => "!", MessageBoxImage.Question => "?", _ => "i" };

        var badge = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(0x26, tone.R, tone.G, tone.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, tone.R, tone.G, tone.B)), BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = glyph, FontSize = 20, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(tone),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var text = new StackPanel { MaxWidth = 380 };
        text.Children.Add(new TextBlock
        {
            Text = caption, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), FontSize = 17, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE9, 0xF5)), TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = message, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA7, 0xAF, 0xCB)),
        });
        var top = new DockPanel();
        DockPanel.SetDock(badge, Dock.Left);
        top.Children.Add(badge);
        top.Children.Add(text);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        void Add(string label, MessageBoxResult result, bool primary)
        {
            var b = new Button
            {
                Content = label, MinWidth = 96, Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(18, 8, 18, 8),
                IsDefault = primary, Style = (Style)Application.Current.MainWindow?.TryFindResource(primary ? "PrimaryButton" : "GhostButton")!,
            };
            b.Click += (_, _) => { _result = result; Close(); };
            row.Children.Add(b);
        }
        if (buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel)
        {
            Add(L.T("Yes"), MessageBoxResult.Yes, true);
            Add(L.T("No"), MessageBoxResult.No, false);
            if (buttons == MessageBoxButton.YesNoCancel) Add(L.T("Cancel"), MessageBoxResult.Cancel, false);
            _result = buttons == MessageBoxButton.YesNoCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
        }
        else
        {
            Add(L.T("OK"), MessageBoxResult.OK, true);
            if (buttons == MessageBoxButton.OKCancel) Add(L.T("Cancel"), MessageBoxResult.Cancel, false);
            _result = buttons == MessageBoxButton.OKCancel ? MessageBoxResult.Cancel : MessageBoxResult.OK;
        }

        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(row);
        Content = new Border
        {
            Margin = new Thickness(24), Padding = new Thickness(24, 22, 24, 20), CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x12, 0x1A, 0x33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = 0.5, Color = Color.FromRgb(5, 7, 15) },
            Child = body,
        };

        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close(); // _result already holds the "dismiss" answer (No / Cancel / OK)
        };
    }

    public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage icon)
    {
        var owner = Application.Current?.MainWindow is { IsVisible: true } w ? w : null;
        var dialog = new SetupDialog(message, caption, buttons, icon)
        {
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        dialog.ShowDialog();
        return dialog._result;
    }
}
