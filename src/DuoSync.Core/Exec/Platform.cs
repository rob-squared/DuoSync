using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace DuoSync.Core.Exec;

/// <summary>Bandwidth limiter shared by all copy threads of a run.</summary>
public sealed class Throttle
{
    readonly long _bytesPerSec;
    readonly Stopwatch _sw = Stopwatch.StartNew();
    long _sent;
    readonly object _lock = new();

    public Throttle(int kbPerSec) => _bytesPerSec = Math.Max(0, kbPerSec) * 1024L;
    public bool Enabled => _bytesPerSec > 0;

    public void Consume(int bytes, CancellationToken ct)
    {
        if (!Enabled) return;
        TimeSpan wait;
        lock (_lock)
        {
            _sent += bytes;
            var due = TimeSpan.FromSeconds((double)_sent / _bytesPerSec);
            wait = due - _sw.Elapsed;
            if (_sw.Elapsed > TimeSpan.FromSeconds(10) && wait < TimeSpan.Zero) { _sent = 0; _sw.Restart(); }
        }
        if (wait > TimeSpan.Zero) ct.WaitHandle.WaitOne(wait);
    }
}

public static class Trash
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    const uint FO_DELETE = 3;
    const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;

    public static void Send(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = path + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
            };
            int r = SHFileOperation(ref op);
            if (r != 0) throw new IOException($"Could not move to Recycle Bin (code {r}).");
            return;
        }
        // macOS / other: move into the user's Trash with a unique name
        var trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
        Directory.CreateDirectory(trash);
        var name = Path.GetFileName(path.TrimEnd('/'));
        var dest = Path.Combine(trash, name);
        int i = 1;
        while (File.Exists(dest) || Directory.Exists(dest))
            dest = Path.Combine(trash, $"{Path.GetFileNameWithoutExtension(name)} {i++}{Path.GetExtension(name)}");
        if (Directory.Exists(path)) Directory.Move(path, dest); else File.Move(path, dest);
    }
}

/// <summary>Windows Volume Shadow Copy for reading locked/open files (needs administrator rights).</summary>
public sealed class ShadowCopies : IDisposable
{
    readonly Dictionary<string, (string id, string device)?> _byVolume = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();
    readonly Action<string>? _log;
    public ShadowCopies(Action<string>? log) => _log = log;

    /// <summary>Returns the shadow-copy path for a file, creating a snapshot of its volume on first use.</summary>
    public string? MapPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return null; // network paths have no local VSS
        lock (_lock)
        {
            if (!_byVolume.TryGetValue(root, out var snap))
            {
                snap = Create(root);
                _byVolume[root] = snap;
            }
            if (snap == null) return null;
            return snap.Value.device + "\\" + Path.GetFullPath(path)[root.Length..];
        }
    }

    (string, string)? Create(string volume)
    {
        var script = "$r = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{Volume='" + volume +
                     "'; Context='ClientAccessible'}; if ($r.ReturnValue -ne 0) { exit 1 }; " +
                     "$c = Get-CimInstance Win32_ShadowCopy | Where-Object { $_.ID -eq $r.ShadowID }; Write-Output ($c.ID + '|' + $c.DeviceObject)";
        var (code, output) = Scripts.RunCapture("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", script }, 120);
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains('|'));
        if (code != 0 || line == null) { _log?.Invoke($"Shadow copy of {volume} failed (run as administrator?)"); return null; }
        var parts = line.Split('|');
        _log?.Invoke($"Created shadow copy of {volume}");
        return (parts[0], parts[1]);
    }

    public void Dispose()
    {
        foreach (var s in _byVolume.Values)
        {
            if (s == null) continue;
            Scripts.RunCapture("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command",
                $"Get-CimInstance Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{s.Value.id}' }} | Remove-CimInstance" }, 60);
        }
        _byVolume.Clear();
    }
}

public static class Permissions
{
    public static void Copy(string src, string dst, bool isDir)
    {
        if (OperatingSystem.IsWindows())
        {
            if (isDir)
            {
                var s = new DirectoryInfo(src).GetAccessControl(AccessControlSections.Access);
                var d = new DirectorySecurity();
                d.SetSecurityDescriptorSddlForm(s.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
                new DirectoryInfo(dst).SetAccessControl(d);
            }
            else
            {
                var s = new FileInfo(src).GetAccessControl(AccessControlSections.Access);
                var d = new FileSecurity();
                d.SetSecurityDescriptorSddlForm(s.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
                new FileInfo(dst).SetAccessControl(d);
            }
        }
        else
        {
            File.SetUnixFileMode(dst, File.GetUnixFileMode(src));
        }
    }
}

public static class Priority
{
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool SetThreadPriority(IntPtr h, int p);
    const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000, THREAD_MODE_BACKGROUND_END = 0x00020000;

    /// <summary>Puts the current thread into low CPU + I/O priority (Windows background mode).</summary>
    public static void Begin(bool low)
    {
        if (low && OperatingSystem.IsWindows()) SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
    }
    public static void End(bool low)
    {
        if (low && OperatingSystem.IsWindows()) SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_END);
    }
}
