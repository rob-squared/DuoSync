using System.Globalization;
using System.Text.RegularExpressions;
using DuoSync.Core.Models;

namespace DuoSync.Core.Exec;

/// <summary>Keeps old versions of overwritten/deleted files: "name [yyyy-MM-dd HHmmss].ext" under the archive folder.</summary>
public sealed partial class Archiver
{
    public const string DefaultFolderName = ".duosync_archive";
    readonly ArchiveSettings _s;
    readonly string _pairId;
    readonly HashSet<string> _touched = new(StringComparer.OrdinalIgnoreCase);
    readonly DateTime _stamp = DateTime.Now;

    [GeneratedRegex(@"^(?<stem>.*) \[(?<ts>\d{4}-\d{2}-\d{2} \d{6}(?:-\d+)?)\](?<ext>\.[^.\\/]*)?$")]
    private static partial Regex VersionName();

    public Archiver(ArchiveSettings s, string pairId) { _s = s; _pairId = pairId; }

    public string RootFor(string sideRoot, string side) =>
        string.IsNullOrWhiteSpace(_s.Folder)
            ? Path.Combine(sideRoot, DefaultFolderName)
            : Path.Combine(PathVariables.Expand(_s.Folder), _pairId, side);

    public string Archive(string sideRoot, string side, string rel, string absPath)
    {
        var root = RootFor(sideRoot, side);
        lock (_touched) _touched.Add(root);
        var relDir = Path.GetDirectoryName(rel.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        var dir = Path.Combine(root, relDir);
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(absPath);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var ts = _stamp.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
        var dest = Path.Combine(dir, $"{stem} [{ts}]{ext}");
        int i = 1;
        while (File.Exists(dest)) dest = Path.Combine(dir, $"{stem} [{ts}-{i++}]{ext}");
        var fi = new FileInfo(absPath);
        if (fi.IsReadOnly) fi.IsReadOnly = false;
        File.Move(absPath, dest);
        return dest;
    }

    /// <summary>Apply KeepVersions / KeepDays to the archive folders used this run.</summary>
    public int Purge()
    {
        int removed = 0;
        string[] roots; lock (_touched) roots = _touched.ToArray();
        foreach (var root in roots) removed += PurgeFolder(root, _s.KeepVersions, _s.KeepDays);
        return removed;
    }

    public static int PurgeFolder(string root, int keepVersions, int keepDays)
    {
        if (!Directory.Exists(root)) return 0;
        int removed = 0;
        var cutoff = keepDays > 0 ? DateTime.Now.AddDays(-keepDays) : DateTime.MinValue;
        var groups = new Dictionary<string, List<(string path, DateTime ts)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var m = VersionName().Match(Path.GetFileName(f));
            if (!m.Success) continue;
            var ts = DateTime.ParseExact(m.Groups["ts"].Value[..17], "yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
            var key = Path.Combine(Path.GetDirectoryName(f)!, m.Groups["stem"].Value + m.Groups["ext"].Value);
            if (!groups.TryGetValue(key, out var l)) groups[key] = l = new();
            l.Add((f, ts));
        }
        foreach (var l in groups.Values)
        {
            var ordered = l.OrderByDescending(x => x.ts).ThenByDescending(x => x.path, StringComparer.Ordinal).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                if ((keepVersions > 0 && i >= keepVersions) || ordered[i].ts < cutoff)
                {
                    try { File.Delete(ordered[i].path); removed++; } catch { }
                }
            }
        }
        foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        return removed;
    }
}
