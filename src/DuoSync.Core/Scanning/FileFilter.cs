using System.Text;
using System.Text.RegularExpressions;
using DuoSync.Core.Models;

namespace DuoSync.Core.Scanning;

public sealed class FileFilter
{
    readonly FilterSettings _s;
    readonly List<Matcher> _incFiles, _excFiles, _excFolders, _incFolders;
    readonly DateTime _nowUtc = DateTime.UtcNow;

    sealed record Matcher(Regex Rx, bool PathMatch);

    public FileFilter(FilterSettings s)
    {
        _s = s;
        _incFiles = s.IncludeFiles.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Compile).ToList();
        _excFiles = s.ExcludeFiles.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Compile).ToList();
        _excFolders = s.ExcludeFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Compile).ToList();
        _incFolders = s.IncludeFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Replace('\\', '/').Trim('/')).Select(x => Compile(x.Contains('/') ? x : x + "/")).ToList();
    }

    static Matcher Compile(string pattern)
    {
        pattern = pattern.Trim().Replace('\\', '/');
        if (pattern.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            var rx = pattern[3..];
            return new Matcher(new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), rx.Contains('/'));
        }
        bool pathMatch = pattern.Contains('/');
        pattern = pattern.Trim('/');
        return new Matcher(new Regex("^" + WildcardToRegex(pattern) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), pathMatch);
    }

    public static string WildcardToRegex(string w)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < w.Length; i++)
        {
            char c = w[i];
            if (c == '*')
            {
                if (i + 1 < w.Length && w[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < w.Length && w[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    static bool Any(List<Matcher> ms, string relPath, string name)
    {
        foreach (var m in ms)
            if (m.Rx.IsMatch(m.PathMatch ? relPath : name)) return true;
        return false;
    }

    /// <summary>Should the scanner descend into this folder?</summary>
    public bool IncludeFolder(string relPath, FileAttributes attr)
    {
        var name = relPath[(relPath.LastIndexOf('/') + 1)..];
        if (_s.SkipHidden && attr.HasFlag(FileAttributes.Hidden)) return false;
        if (_s.SkipSystem && attr.HasFlag(FileAttributes.System) && attr.HasFlag(FileAttributes.Hidden)) return false;
        if (_s.SkipSymlinks && attr.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (Any(_excFolders, relPath, name)) return false;
        if (_incFolders.Count > 0)
        {
            // keep the folder if it is inside, or on the way to, an included folder
            foreach (var inc in _s.IncludeFolders.Select(x => x.Replace('\\', '/').Trim('/')))
            {
                if (relPath.Equals(inc, StringComparison.OrdinalIgnoreCase)) return true;
                if (relPath.StartsWith(inc + "/", StringComparison.OrdinalIgnoreCase)) return true;
                if (inc.StartsWith(relPath + "/", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        return true;
    }

    bool InIncludedFolder(string relPath)
    {
        if (_s.IncludeFolders.Count == 0) return true;
        foreach (var inc in _s.IncludeFolders.Select(x => x.Replace('\\', '/').Trim('/')))
            if (relPath.StartsWith(inc + "/", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public bool IncludeFile(FileEntry e)
    {
        var name = e.Name;
        if (_s.SkipHidden && e.Attributes.HasFlag(FileAttributes.Hidden)) return false;
        if (_s.SkipSystem && e.Attributes.HasFlag(FileAttributes.System)) return false;
        if (_s.SkipSymlinks && e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (!InIncludedFolder(e.RelPath)) return false;
        if (_incFiles.Count > 0 && !Any(_incFiles, e.RelPath, name)) return false;
        if (Any(_excFiles, e.RelPath, name)) return false;
        if (_s.MinSizeBytes is { } min && e.Size < min) return false;
        if (_s.MaxSizeBytes is { } max && e.Size > max) return false;
        var age = (_nowUtc - e.MTimeUtc).TotalDays;
        if (_s.ModifiedWithinDays is { } w && age > w) return false;
        if (_s.ModifiedOlderThanDays is { } o && age < o) return false;
        return true;
    }

    /// <summary>Filter check for paths known only from the tracking database (no attributes).</summary>
    public bool IncludePathOnly(string relPath)
    {
        var name = relPath[(relPath.LastIndexOf('/') + 1)..];
        var parts = relPath.Split('/');
        var acc = "";
        for (int i = 0; i < parts.Length - 1; i++)
        {
            acc = i == 0 ? parts[0] : acc + "/" + parts[i];
            if (Any(_excFolders, acc, parts[i])) return false;
        }
        if (!InIncludedFolder(relPath)) return false;
        if (_incFiles.Count > 0 && !Any(_incFiles, relPath, name)) return false;
        return !Any(_excFiles, relPath, name);
    }
}
