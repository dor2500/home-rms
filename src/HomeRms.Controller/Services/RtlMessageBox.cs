using System.Windows;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Services;

/// <summary>
/// <see cref="MessageBox"/> that reads right to left (RtlReading + RightAlign) while the UI is in Hebrew.
/// Same overloads the controller uses; texts are expected to be translated already (L.T).
/// </summary>
public static class RtlMessageBox
{
    private static MessageBoxOptions Options => L.IsRightToLeft ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;

    public static MessageBoxResult Show(string text) =>
        MessageBox.Show(text, "Home RMS", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, Options);

    public static MessageBoxResult Show(string text, string caption) =>
        MessageBox.Show(text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, Options);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button) =>
        MessageBox.Show(text, caption, button, MessageBoxImage.None, MessageBoxResult.None, Options);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
        MessageBox.Show(text, caption, button, icon, MessageBoxResult.None, Options);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        MessageBox.Show(text, caption, button, icon, defaultResult, Options);

    public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
        MessageBox.Show(owner, text, caption, button, icon, MessageBoxResult.None, Options);

    public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        MessageBox.Show(owner, text, caption, button, icon, defaultResult, Options);
}
