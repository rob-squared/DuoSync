using System.Diagnostics;
using System.Security;
using DuoSync.Core.Exec;

namespace DuoSync.Core.Engine;

/// <summary>
/// Installs the headless engine ("duosync-cli engine") so it runs in the background without the app open:
///  Windows: a Task Scheduler task at system start-up as SYSTEM (runs even when nobody is logged on). Needs an elevated prompt.
///  macOS:   a LaunchAgent (runs at login) or, with system=true, a LaunchDaemon (runs at boot; needs sudo).
/// </summary>
public static class ServiceInstaller
{
    public const string TaskName = "DuoSync Engine";
    public const string Label = "com.duosync.engine";

    public static string FindCli()
    {
        var dir = AppContext.BaseDirectory;
        var name = OperatingSystem.IsWindows() ? "duosync-cli.exe" : "duosync-cli";
        var p = Path.Combine(dir, name);
        if (File.Exists(p)) return p;
        var proc = Environment.ProcessPath;
        if (proc != null && Path.GetFileNameWithoutExtension(proc).Equals("duosync-cli", StringComparison.OrdinalIgnoreCase)) return proc;
        throw new FileNotFoundException("duosync-cli command-line tool not found next to the app: " + p);
    }

    public static (bool ok, string message) Install(bool system = false)
    {
        var cli = FindCli();
        var home = AppPaths.Root;
        if (OperatingSystem.IsWindows())
        {
            var tr = $"\"{cli}\" engine --home \"{home}\"";
            var args = new List<string> { "/Create", "/F", "/TN", TaskName, "/TR", tr, "/SC", "ONSTART", "/RL", "HIGHEST", "/RU", "SYSTEM" };
            var (code, output) = Scripts.RunCapture("schtasks.exe", args.ToArray(), 60);
            if (code != 0) return (false, output.Trim() + "\n(Run from an administrator prompt.)");
            Scripts.RunCapture("schtasks.exe", new[] { "/Run", "/TN", TaskName }, 30);
            return (true, $"Installed scheduled task \"{TaskName}\" (runs at start-up as SYSTEM) and started it.");
        }
        if (OperatingSystem.IsMacOS())
        {
            var plistDir = system ? "/Library/LaunchDaemons" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
            Directory.CreateDirectory(plistDir);
            var plist = Path.Combine(plistDir, Label + ".plist");
            var logs = AppPaths.Logs;
            File.WriteAllText(plist, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>{Label}</string>
                  <key>ProgramArguments</key><array>
                    <string>{SecurityElement.Escape(cli)}</string><string>engine</string><string>--home</string><string>{SecurityElement.Escape(home)}</string>
                  </array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><true/>
                  <key>ProcessType</key><string>Background</string>
                  <key>StandardOutPath</key><string>{SecurityElement.Escape(Path.Combine(logs, "engine.out.log"))}</string>
                  <key>StandardErrorPath</key><string>{SecurityElement.Escape(Path.Combine(logs, "engine.err.log"))}</string>
                </dict></plist>
                """);
            Scripts.RunCapture("/bin/launchctl", new[] { "unload", plist }, 30);
            var (code, output) = Scripts.RunCapture("/bin/launchctl", new[] { "load", "-w", plist }, 30);
            return code == 0 ? (true, $"Installed {(system ? "LaunchDaemon" : "LaunchAgent")} {plist} and started it.") : (false, output);
        }
        return (false, "Background service install is supported on Windows and macOS only. On Linux, run 'duosync-cli engine' from systemd.");
    }

    public static (bool ok, string message) Uninstall(bool system = false)
    {
        if (OperatingSystem.IsWindows())
        {
            Scripts.RunCapture("schtasks.exe", new[] { "/End", "/TN", TaskName }, 30);
            var (code, output) = Scripts.RunCapture("schtasks.exe", new[] { "/Delete", "/F", "/TN", TaskName }, 30);
            return (code == 0, code == 0 ? "Removed the scheduled task." : output);
        }
        if (OperatingSystem.IsMacOS())
        {
            var plistDir = system ? "/Library/LaunchDaemons" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
            var plist = Path.Combine(plistDir, Label + ".plist");
            Scripts.RunCapture("/bin/launchctl", new[] { "unload", "-w", plist }, 30);
            if (File.Exists(plist)) File.Delete(plist);
            return (true, "Removed " + plist);
        }
        return (false, "Not supported on this platform.");
    }

    public static bool IsInstalled()
    {
        if (OperatingSystem.IsWindows())
            return Scripts.RunCapture("schtasks.exe", new[] { "/Query", "/TN", TaskName }, 20).code == 0;
        if (OperatingSystem.IsMacOS())
            return File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist"))
                || File.Exists(Path.Combine("/Library/LaunchDaemons", Label + ".plist"));
        return false;
    }

    /// <summary>Is a headless engine already answering on the web port? (The app then doesn't start its own scheduler.)</summary>
    public static bool EngineResponding(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            var r = http.GetAsync($"http://localhost:{port}/api/summary?public=1").GetAwaiter().GetResult();
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Start at login: Windows Run registry key via reg.exe / macOS LaunchAgent for the GUI app.</summary>
    public static void SetAppStartAtLogin(string appPath, bool enable)
    {
        if (OperatingSystem.IsWindows())
        {
            if (enable) Scripts.RunCapture("reg.exe", new[] { "add", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "DuoSync", "/t", "REG_SZ", "/d", $"\"{appPath}\" --tray", "/f" }, 20);
            else Scripts.RunCapture("reg.exe", new[] { "delete", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "DuoSync", "/f" }, 20);
        }
        else if (OperatingSystem.IsMacOS())
        {
            var plist = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "com.duosync.app.plist");
            if (enable)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(plist)!);
                File.WriteAllText(plist, $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                    <plist version="1.0"><dict>
                      <key>Label</key><string>com.duosync.app</string>
                      <key>ProgramArguments</key><array><string>{SecurityElement.Escape(appPath)}</string><string>--tray</string></array>
                      <key>RunAtLoad</key><true/>
                    </dict></plist>
                    """);
            }
            else if (File.Exists(plist)) File.Delete(plist);
        }
    }

    public static bool AppStartsAtLogin()
    {
        if (OperatingSystem.IsWindows())
            return Scripts.RunCapture("reg.exe", new[] { "query", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "DuoSync" }, 20).code == 0;
        if (OperatingSystem.IsMacOS())
            return File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "com.duosync.app.plist"));
        return false;
    }

    public static void OpenInShell(string pathOrUrl)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", pathOrUrl);
            else Process.Start("xdg-open", pathOrUrl);
        }
        catch { }
    }
}
