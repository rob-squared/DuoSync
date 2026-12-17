using System.Text.RegularExpressions;

namespace DuoSync.Core;

/// <summary>
/// Expands variable paths:
///   %NAME% or $NAME / ${NAME}  environment variables
///   {HOME} {DOCUMENTS} {DESKTOP} {COMPUTER} {USER}
///   {DATE:yyyy-MM-dd} {TIME:HHmm}         current date/time with a .NET format
///   {DRIVE:MyUsbLabel}                    root of the volume with that label (Windows drive letter or /Volumes/label)
///   ~                                     home folder (at the start of the path)
/// </summary>
public static partial class PathVariables
{
    [GeneratedRegex(@"\{(?<name>[A-Za-z]+)(?::(?<arg>[^}]*))?\}")] private static partial Regex Brace();
    [GeneratedRegex(@"%(?<name>[A-Za-z0-9_]+)%")] private static partial Regex Percent();
    [GeneratedRegex(@"\$\{?(?<name>[A-Za-z_][A-Za-z0-9_]*)\}?")] private static partial Regex Dollar();

    public static string Expand(string path, DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var t = now ?? DateTime.Now;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var s = path.Trim();
        if (s == "~" || s.StartsWith("~/") || s.StartsWith("~\\")) s = home + s[1..];

        s = Brace().Replace(s, m =>
        {
            var arg = m.Groups["arg"].Success ? m.Groups["arg"].Value : null;
            return m.Groups["name"].Value.ToUpperInvariant() switch
            {
                "HOME" => home,
                "DOCUMENTS" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "DESKTOP" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "COMPUTER" => Environment.MachineName,
                "USER" => Environment.UserName,
                "DATE" => t.ToString(arg ?? "yyyy-MM-dd"),
                "TIME" => t.ToString(arg ?? "HHmmss"),
                "DRIVE" => FindVolume(arg ?? "") ?? m.Value,
                _ => m.Value,
            };
        });
        s = Percent().Replace(s, m => Environment.GetEnvironmentVariable(m.Groups["name"].Value) ?? m.Value);
        if (!OperatingSystem.IsWindows())
            s = Dollar().Replace(s, m => Environment.GetEnvironmentVariable(m.Groups["name"].Value) ?? m.Value);
        return s;
    }

    public static string? FindVolume(string label)
    {
        if (string.IsNullOrEmpty(label)) return null;
        if (OperatingSystem.IsMacOS())
        {
            var p = Path.Combine("/Volumes", label);
            return Directory.Exists(p) ? p : null;
        }
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && string.Equals(d.VolumeLabel, label, StringComparison.OrdinalIgnoreCase))
                    return d.RootDirectory.FullName.TrimEnd('\\', '/');
            }
            catch { }
        }
        return null;
    }

    public static bool IsUnresolved(string expanded) => expanded.Contains("{DRIVE:", StringComparison.OrdinalIgnoreCase);
}
