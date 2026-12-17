using System.Globalization;
using System.Text;
using DuoSync.Core.Compare;
using DuoSync.Core.Models;
using DuoSync.Core.Scanning;

namespace DuoSync.Core.Runner;

public static class CsvExport
{
    static string Q(string? s) => s == null ? "" : (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s);
    static string T(DateTime? d) => d?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";

    public static void Comparison(IEnumerable<SyncItem> items, string file)
    {
        var sb = new StringBuilder("Pair,Path,Type,Status,Action,SourceSize,SourceModified,TargetSize,TargetModified,Note,Reviewed,Outcome,Error\n");
        foreach (var i in items)
            sb.Append(string.Join(",", Q(i.PairId), Q(i.RelPath), i.IsDir ? "Folder" : "File", i.Status, i.Action,
                i.Source?.Size.ToString(CultureInfo.InvariantCulture) ?? "", T(i.Source?.MTimeUtc),
                i.Target?.Size.ToString(CultureInfo.InvariantCulture) ?? "", T(i.Target?.MTimeUtc),
                Q(i.Note), i.Reviewed ? "yes" : "", i.Outcome, Q(i.Error))).Append('\n');
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }

    public static void Listing(ScanResult scan, string file)
    {
        var sb = new StringBuilder("Path,Type,Size,Modified,Attributes\n");
        foreach (var e in scan.Entries.Values.OrderBy(e => e.RelPath, StringComparer.OrdinalIgnoreCase))
            sb.Append(string.Join(",", Q(e.RelPath), e.IsDir ? "Folder" : "File", e.IsDir ? "" : e.Size.ToString(CultureInfo.InvariantCulture), T(e.MTimeUtc), Q(e.Attributes.ToString()))).Append('\n');
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }
}

/// <summary>Folder snapshots: record a folder's listing now, compare against it later.</summary>
public static class Snapshot
{
    public sealed record Entry(string Path, bool Dir, long Size, long Ticks);

    public static int Save(string folder, string file, FilterSettings? filters = null)
    {
        var scan = Scanner.Scan(PathVariables.Expand(folder), new FileFilter(filters ?? new FilterSettings()), 4, false);
        if (!scan.RootExists) throw new DirectoryNotFoundException(folder);
        var list = scan.Entries.Values.Select(e => new Entry(e.RelPath, e.IsDir, e.Size, e.MTimeUtc.Ticks)).OrderBy(e => e.Path).ToList();
        Json.WriteFileAtomic(file, Json.Serialize(new { folder, savedUtc = DateTime.UtcNow, entries = list }));
        return list.Count;
    }

    public sealed class Diff
    {
        public List<string> Added { get; } = new();
        public List<string> Removed { get; } = new();
        public List<string> Changed { get; } = new();
    }

    public static Diff Compare(string folder, string file, FilterSettings? filters = null)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        var old = doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => new Entry(e.GetProperty("path").GetString()!, e.GetProperty("dir").GetBoolean(), e.GetProperty("size").GetInt64(), e.GetProperty("ticks").GetInt64()))
            .ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var scan = Scanner.Scan(PathVariables.Expand(folder), new FileFilter(filters ?? new FilterSettings()), 4, false);
        var d = new Diff();
        foreach (var e in scan.Entries.Values)
        {
            if (!old.TryGetValue(e.RelPath, out var o)) d.Added.Add(e.RelPath);
            else if (!e.IsDir && (o.Size != e.Size || Math.Abs(o.Ticks - e.MTimeUtc.Ticks) > TimeSpan.TicksPerSecond * 2)) d.Changed.Add(e.RelPath);
        }
        foreach (var k in old.Keys) if (!scan.Entries.ContainsKey(k)) d.Removed.Add(k);
        d.Added.Sort(); d.Removed.Sort(); d.Changed.Sort();
        return d;
    }
}
