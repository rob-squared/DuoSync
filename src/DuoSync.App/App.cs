using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using DuoSync.Core;
using DuoSync.Core.Engine;

namespace DuoSync.App;

public sealed class App : Application
{
    IEngineHost? _host;
    MainWindow? _main;
    TrayIcon? _tray;
    NativeMenu? _runMenu;
    bool _quitting;
    string _trayKey = "";

    public override void Initialize()
    {
        Name = "DuoSync";
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://DuoSync/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml"),
        });
    }

    public void ApplyTheme(string theme) => RequestedThemeVariant = theme switch
    {
        "Dark" => ThemeVariant.Dark,
        "Light" => ThemeVariant.Light,
        _ => ThemeVariant.Default,
    };

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var startHidden = desktop.Args?.Contains("--tray") == true;
            var settings = AppSettings.Load();
            ApplyTheme(settings.Theme);
            Dispatcher.UIThread.Post(async () => await Start(desktop, settings, startHidden));

            desktop.ShutdownRequested += (_, _) =>
            {
                // OS log-off / shutdown or Quit: run the "at shutdown" profiles if this app hosts the scheduler
                if (_host is LocalEngineHost local) local.Engine.RunShutdownProfiles(TimeSpan.FromMinutes(2));
            };
            desktop.Exit += (_, _) => _host?.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }

    async Task Start(IClassicDesktopStyleApplicationLifetime desktop, AppSettings settings, bool startHidden)
    {
        if (settings.AdminPasswordHash != null)
        {
            for (int attempt = 0; ; attempt++)
            {
                var pw = await Ui.Prompt(null, "DuoSync", attempt == 0 ? "Administrative password:" : "Wrong password. Try again:", password: true);
                if (pw == null) { desktop.Shutdown(); return; }
                if (AppSettings.CheckPassword(settings.AdminPasswordHash, pw)) break;
            }
        }

        // If the background service is already running, talk to it instead of starting a second scheduler.
        _host = ServiceInstaller.EngineResponding(settings.WebPort)
            ? new RemoteEngineHost(settings)
            : new LocalEngineHost(settings);

        _main = new MainWindow(_host);
        desktop.MainWindow = _main;
        SetupTray();
        if (!startHidden) _main.Show();
    }

    void SetupTray()
    {
        WindowIcon? icon = null;
        try { icon = new WindowIcon(AssetLoader.Open(new Uri("avares://DuoSync/Assets/icon.png"))); } catch { }

        var open = new NativeMenuItem("Open DuoSync");
        open.Click += (_, _) => _main?.ShowAndActivate();
        _runMenu = new NativeMenu();
        var run = new NativeMenuItem("Run profile") { Menu = _runMenu };
        var dash = new NativeMenuItem("Engine dashboard");
        dash.Click += (_, _) => { if (_host != null) ServiceInstaller.OpenInShell(_host.DashboardUrl); };
        var quit = new NativeMenuItem("Quit DuoSync");
        quit.Click += (_, _) => Quit();

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(run);
        menu.Items.Add(dash);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);

        _tray = new TrayIcon { Icon = icon, ToolTipText = "DuoSync", Menu = menu, IsVisible = true };
        _tray.Clicked += (_, _) => _main?.ShowAndActivate();
        TrayIcon.SetIcons(this, new TrayIcons { _tray });
    }

    /// <summary>Refresh tray tooltip and the "Run profile" submenu.</summary>
    public void UpdateTray(List<ProfileStatus> status)
    {
        if (_tray == null || _runMenu == null) return;
        var local = status.Where(s => !s.Remote).ToList();
        var running = local.Where(s => s.State is ProfileState.Running or ProfileState.Paused).ToList();
        _tray.ToolTipText = running.Count > 0
            ? "DuoSync — " + string.Join(", ", running.Select(r => $"{r.Name} {r.Progress:F0}%"))
            : local.Any(s => s.LastStatus is "Failed" or "Aborted" || s.Alert) ? "DuoSync — a profile needs attention" : "DuoSync — all good";

        var key = string.Join("|", local.Select(s => s.Id + s.Name));
        if (key == _trayKey) return;
        _trayKey = key;
        _runMenu.Items.Clear();
        foreach (var s in local)
        {
            var id = s.Id;
            var mi = new NativeMenuItem(s.Name);
            mi.Click += (_, _) => _host?.RunNow(id);
            _runMenu.Items.Add(mi);
        }
        if (local.Count == 0) _runMenu.Items.Add(new NativeMenuItem("(no profiles)") { IsEnabled = false });
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        if (_main != null) { _main.AllowClose = true; _main.Close(); }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) d.Shutdown();
    }
}
