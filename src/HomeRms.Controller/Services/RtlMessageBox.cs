using System.Windows;
using HomeRms.Controller.Views;

namespace HomeRms.Controller.Services;

/// <summary>
/// MessageBox-style API for the controller's prompts and errors. Since v3.0 every call shows the themed
/// in-app <see cref="AuroraDialog"/> (glass card centred on its owner, severity icon, Enter / Esc,
/// right to left while the UI is in Hebrew) instead of the native Windows MessageBox.
/// Same overloads as before; texts are expected to be translated already (L.T).
/// </summary>
public static class RtlMessageBox
{
    public static MessageBoxResult Show(string text) =>
        AuroraDialog.Show(null, text, "Home RMS", MessageBoxButton.OK, MessageBoxImage.None);

    public static MessageBoxResult Show(string text, string caption) =>
        AuroraDialog.Show(null, text, caption, MessageBoxButton.OK, MessageBoxImage.None);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button) =>
        AuroraDialog.Show(null, text, caption, button, MessageBoxImage.None);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
        AuroraDialog.Show(null, text, caption, button, icon);

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        AuroraDialog.Show(null, text, caption, button, icon, defaultResult);

    public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
        AuroraDialog.Show(owner, text, caption, button, icon);

    public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        AuroraDialog.Show(owner, text, caption, button, icon, defaultResult);
}
