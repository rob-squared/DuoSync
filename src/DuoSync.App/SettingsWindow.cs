using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DuoSync.Core;
using DuoSync.Core.Engine;
using static DuoSync.App.Ui;

namespace DuoSync.App;

public sealed class SettingsWindow : Window
{
    public SettingsWindow(AppSettings s)
    {
        Title = "DuoSync settings";
        Width = 760; Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var prevChanged = Ui.Changed;
        Ui.Changed = null; // nothing to auto-save here; Save button below
        Closed += (_, _) => Ui.Changed = prevChanged;

        var adminState = new TextBlock { Text = s.AdminPasswordHash == null ? "No administrative password." : "An administrative password is set.", VerticalAlignment = VerticalAlignment.Center };
        var setAdmin = Btn("Set…", async () =>
        {
            var pw = await Prompt(this, "Administrative password", "New password (asked when DuoSync opens). Leave empty to remove it.", true);
            if (pw == null) return;
            s.AdminPasswordHash = pw.Length == 0 ? null : AppSettings.HashPassword(pw);
            adminState.Text = s.AdminPasswordHash == null ? "No administrative password." : "An administrative password is set.";
        });

        var webPw = new TextBox { PasswordChar = '•', Watermark = string.IsNullOrEmpty(s.WebPasswordProtected) ? "none — anyone on this computer can use it" : "(saved — type to change)", Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
        webPw.TextChanged += (_, _) => s.WebPasswordProtected = string.IsNullOrEmpty(webPw.Text) ? s.WebPasswordProtected : SecretProtector.Protect(webPw.Text);
        var clearWebPw = Btn("Remove password", () => { s.WebPasswordProtected = null; webPw.Text = ""; webPw.Watermark = "none"; });
        var pushPw = new TextBox { PasswordChar = '•', Watermark = "password of the central engine", Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
        pushPw.TextChanged += (_, _) => { if (!string.IsNullOrEmpty(pushPw.Text)) s.PushPasswordProtected = SecretProtector.Protect(pushPw.Text); };

        var serviceState = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        void RefreshService() => serviceState.Text = ServiceInstaller.IsInstalled() ? "Installed — the scheduler runs in the background even when this app is closed." : "Not installed — schedules run while this app is open (it can sit in the tray / menu bar).";
        RefreshService();
        var install = Btn(OperatingSystem.IsWindows() ? "Install background service…" : "Install background agent…", async () =>
        {
            var (ok, msg) = await Task.Run(() => ServiceInstaller.Install());
            RefreshService();
            await Info(this, ok ? "Installed" : "Could not install", msg + (ok ? "\n\nRestart DuoSync so the app connects to it." : ""));
        });
        var uninstall = Btn("Remove", async () =>
        {
            var (_, msg) = await Task.Run(() => ServiceInstaller.Uninstall());
            RefreshService();
            await Info(this, "Background service", msg);
        });

        var startLogin = Check("Start DuoSync (in the tray) when I log in", ServiceInstaller.AppStartsAtLogin(), v =>
        {
            var exe = Environment.ProcessPath;
            if (exe != null) ServiceInstaller.SetAppStartAtLogin(exe, v);
        });

        var time = new TextBlock { Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center };
        var checkTime = Btn("Check clock", async () =>
        {
            time.Text = "Checking…";
            var off = await Task.Run(() => SystemInfo.InternetTimeOffset());
            time.Text = off is { } o ? $"This computer's clock is {Math.Abs(o.TotalSeconds):F2} s {(o.TotalSeconds >= 0 ? "behind" : "ahead of")} internet time." : "Could not reach pool.ntp.org.";
        });

        var save = new Button { Content = "Save", MinWidth = 90 };
        save.Classes.Add("accent");
        save.Click += (_, _) => { s.Save(); Saved = true; Close(); };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        cancel.Click += (_, _) => Close();

        var page = Page(
            Header("Appearance"),
            Row("Theme", Choice(Enum.TryParse<ThemeChoice>(s.Theme, out var t) ? t : ThemeChoice.System, v => s.Theme = v.ToString())),
            Check("Closing the window keeps DuoSync running in the tray / menu bar", s.MinimizeToTray, v => s.MinimizeToTray = v),
            startLogin,

            Header("Security"),
            Row("Administrative password", HStack(10, adminState, setAdmin)),

            Header("Background engine"),
            Hint("The engine runs scheduled, real-time, start-up and drive-connected profiles."),
            Row("Background service", Stack(serviceState, HStack(8, install, uninstall))),
            Row("Profiles that may run at once", Number(s.MaxConcurrentProfiles, 1, 16, v => s.MaxConcurrentProfiles = (int)v)),
            Check(OperatingSystem.IsWindows() ? "Also write results to the Windows Event Log" : "Also write results to the system log", s.WriteSystemLog, v => s.WriteSystemLog = v),
            Row("This computer's name in dashboards", Text(s.NodeName, v => s.NodeName = v)),

            Header("Web interface and API"),
            Hint($"Open http://localhost:{s.WebPort}/ for the dashboard, /status for a read-only page, /control for a run/stop page, /rss for a feed and /api/… for JSON."),
            Row("Port", Number(s.WebPort, 1024, 65535, v => s.WebPort = (int)v)),
            Check("Allow other computers on the network to connect (Windows may need: netsh http add urlacl url=http://+:PORT/ user=Everyone)", s.WebListenOnNetwork, v => s.WebListenOnNetwork = v),
            Row("Password", HStack(8, webPw, clearWebPw)),
            Check("Allow the run/stop page without a password", s.WebAllowControlWithoutPassword, v => s.WebAllowControlWithoutPassword = v),
            Row("Send status to a central engine", Text(s.PushToUrl, v => s.PushToUrl = string.IsNullOrWhiteSpace(v) ? null : v.Trim(), "http://server:8765")),
            Row("Central engine password", pushPw),

            Header("Clock"),
            Hint("Two computers whose clocks differ can make files look newer than they are."),
            HStack(10, checkTime, time),

            Header("Data folder"),
            Hint(AppPaths.Root + "   (set DUOSYNC_HOME, or put a file named portable.flag next to the app, to keep everything beside the program)"),
            Btn("Open data folder", () => ServiceInstaller.OpenInShell(AppPaths.Root)));

        var root = new DockPanel();
        var buttons = HStack(8, save, cancel).Also(h => { h.HorizontalAlignment = HorizontalAlignment.Right; h.Margin = new Thickness(16, 8, 16, 14); });
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(page);
        Content = root;
    }

    public bool Saved { get; private set; }
}

public enum ThemeChoice { System, Light, Dark }
