using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>Small themed single-line input prompt (rename, new folder, MAC address ...).</summary>
public sealed class InputDialog : Window
{
    private readonly TextBox _box;
    private readonly TextBlock _error;
    private readonly Func<string, string?>? _validate;

    private InputDialog(string title, string label, string initial, Func<string, string?>? validate)
    {
        _validate = validate;
        Title = title;
        // Aurora Glass: borderless, transparent window holding a glass card (same look as AuroraDialog)
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Width = 468;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };

        var root = new StackPanel();
        var heading = new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        root.Children.Add(heading);
        var labelText = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        root.Children.Add(labelText);

        _box = new TextBox { Text = initial, FlowDirection = FlowDirection.LeftToRight };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Accept();
            else if (e.Key == Key.Escape) DialogResult = false;
        };
        root.Children.Add(_box);

        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        root.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var ok = new Button { Content = L.T("OK"), MinWidth = 96, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        ok.Click += (_, _) => Accept();
        var cancel = new Button { Content = L.T("Cancel"), MinWidth = 96, IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "GhostButton");
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);

        var card = new Border
        {
            Margin = new Thickness(24), Padding = new Thickness(24, 22, 24, 20), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20), Child = root,
        };
        card.SetResourceReference(Border.BackgroundProperty, "OverlayBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        card.SetResourceReference(EffectProperty, "ShadowPopup");
        Content = card;
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Loaded += (_, _) =>
        {
            _box.Focus();
            var dot = initial.LastIndexOf('.');
            if (dot > 0) _box.Select(0, dot);
            else _box.SelectAll();
        };
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }
        catch
        {
            // Older Windows: keep the default title bar
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void Accept()
    {
        var err = _validate?.Invoke(_box.Text.Trim());
        if (err is not null)
        {
            _error.Text = err;
            _error.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }

    /// <summary>Shows the prompt; returns the trimmed text or null when cancelled.</summary>
    public static string? Prompt(DependencyObject? ownerHint, string title, string label, string initial = "", Func<string, string?>? validate = null)
    {
        var dlg = new InputDialog(title, label, initial, validate)
        {
            Owner = ownerHint is null ? Application.Current?.MainWindow : Window.GetWindow(ownerHint)
        };
        return dlg.ShowDialog() == true ? dlg._box.Text.Trim() : null;
    }
}
