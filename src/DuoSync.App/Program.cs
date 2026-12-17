using Avalonia;

namespace DuoSync.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // single instance: if another copy is running, just exit (it lives in the tray / menu bar)
        using var mutex = new Mutex(true, "DuoSync.App.SingleInstance", out bool first);
        if (!first) return;

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
