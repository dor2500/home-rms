using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace HomeRms.Controller.Mac;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var shot = Arg(args, "--screenshot");
            if (shot is null)
            {
                desktop.MainWindow = new MainWindow();
            }
            else
            {
                // Design preview: --screenshot <png> [--lang en|he] [--theme dark|light]
                // [--preview-session "<name>"] [--page 0..6] renders sample data, saves a PNG and exits.
                if (string.Equals(Arg(args, "--theme"), "light", StringComparison.OrdinalIgnoreCase))
                    RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                HomeRms.Shared.Localization.L.SetLanguage(Arg(args, "--lang") ?? "en");
                var window = new MainWindow(preview: true) { Width = 1360, Height = 840 };
                desktop.MainWindow = window;
                window.Opened += async (_, _) =>
                {
                    var page = int.TryParse(Arg(args, "--page"), out var p) ? p : 0;
                    if (Arg(args, "--preview-session") is { } session) window.PreviewSession(session, page);
                    await Task.Delay(900);
                    var size = new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height);
                    using var bitmap = new RenderTargetBitmap(size);
                    bitmap.Render(window);
                    bitmap.Save(shot);
                    desktop.Shutdown();
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
