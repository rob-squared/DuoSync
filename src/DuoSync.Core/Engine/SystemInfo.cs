using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DuoSync.Core.Exec;

namespace DuoSync.Core.Engine;

public static partial class SystemInfo
{
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    [GeneratedRegex(@"(\d+)%")] private static partial Regex Pct();

    static (bool onBattery, int percent) _cached;
    static DateTime _cachedAt;

    /// <summary>(on battery, battery %). Desktop machines report (false, 100).</summary>
    public static (bool onBattery, int percent) Battery()
    {
        if (DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(60)) return _cached;
        (bool, int) r = (false, 100);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (GetSystemPowerStatus(out var s))
                    r = (s.ACLineStatus == 0, s.BatteryLifePercent == 255 ? 100 : s.BatteryLifePercent);
            }
            else if (OperatingSystem.IsMacOS())
            {
                var (_, o) = Scripts.RunCapture("/usr/bin/pmset", new[] { "-g", "batt" }, 10);
                var m = Pct().Match(o);
                r = (o.Contains("Battery Power"), m.Success ? int.Parse(m.Groups[1].Value) : 100);
            }
        }
        catch { }
        _cached = r; _cachedAt = DateTime.UtcNow;
        return r;
    }

    public static IEnumerable<string> IpAddresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    yield return ua.Address.ToString();
        }
    }

    public static bool ProcessRunning(string name)
    {
        name = Path.GetFileNameWithoutExtension(name.Trim());
        try { return Process.GetProcessesByName(name).Length > 0; } catch { return false; }
    }

    /// <summary>Write to the Windows Application event log / macOS unified log (best effort).</summary>
    public static void SystemLog(string message, bool error)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Scripts.RunCapture("eventcreate", new[] { "/T", error ? "ERROR" : "INFORMATION", "/ID", error ? "2" : "1", "/L", "APPLICATION", "/SO", "DuoSync", "/D", message.Length > 30000 ? message[..30000] : message }, 15);
            else
                Scripts.RunCapture("/usr/bin/logger", new[] { "-t", "DuoSync", message }, 15);
        }
        catch { }
    }

    /// <summary>Clock offset from an SNTP server (positive = local clock is behind).</summary>
    public static TimeSpan? InternetTimeOffset(string server = "pool.ntp.org")
    {
        try
        {
            var data = new byte[48]; data[0] = 0x1B;
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 3000 };
            var t1 = DateTime.UtcNow;
            sock.Connect(server, 123);
            sock.Send(data);
            sock.Receive(data);
            var t4 = DateTime.UtcNow;
            ulong ip = (ulong)data[40] << 24 | (ulong)data[41] << 16 | (ulong)data[42] << 8 | data[43];
            ulong fp = (ulong)data[44] << 24 | (ulong)data[45] << 16 | (ulong)data[46] << 8 | data[47];
            var ms = ip * 1000 + fp * 1000 / 0x100000000UL;
            var server_ = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms);
            var local = t1 + (t4 - t1) / 2;
            return server_ - local;
        }
        catch { return null; }
    }
}
