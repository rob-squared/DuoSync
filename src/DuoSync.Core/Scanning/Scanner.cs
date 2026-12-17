using System.Collections.Concurrent;
using DuoSync.Core.Transform;

namespace DuoSync.Core.Scanning;

public sealed class FileEntry
{
    /// <summary>Relative path with '/' separators.</summary>
    public required string RelPath { get; init; }
    public bool IsDir { get; init; }
    public long Size { get; init; }
    public DateTime MTimeUtc { get; init; }
    public FileAttributes Attributes { get; init; }
    /// <summary>Actual on-disk relative path when the target stores transformed (compressed/encrypted) files.</summary>
    public string? StoredRelPath { get; init; }
    public string Name => RelPath[(RelPath.LastIndexOf('/') + 1)..];
    public override string ToString() => $"{RelPath} ({Size} bytes, {MTimeUtc:u})";
}

public sealed class ScanResult
{
    public Dictionary<string, FileEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Paths that exist but were excluded by filters — never treated as deleted.</summary>
    public HashSet<string> Excluded { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Errors { get; } = new();
    public bool RootExists { get; set; }
    public int FileCount => Entries.Values.Count(e => !e.IsDir);
    public long TotalBytes => Entries.Values.Where(e => !e.IsDir).Sum(e => e.Size);
}

public static class Scanner
{
    static readonly EnumerationOptions Opts = new()
    {
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0,
    };

    public static string Combine(string root, string rel) =>
        rel.Length == 0 ? root : Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <param name="subRoots">Limit the scan to these relative folders (recursive). Null = whole tree.</param>
    public static ScanResult Scan(string root, FileFilter filter, int threads, bool transformed,
        IEnumerable<string>? subRoots = null, CancellationToken ct = default, Action<int>? progress = null)
    {
        var result = new ScanResult { RootExists = Directory.Exists(root) };
        if (!result.RootExists) return result;

        var queue = new BlockingCollection<string>(new ConcurrentQueue<string>());
        var entries = new ConcurrentDictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var excluded = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var errors = new ConcurrentBag<string>();
        int pending = 0, found = 0;

        void Enqueue(string rel) { Interlocked.Increment(ref pending); queue.Add(rel); }

        if (subRoots == null) Enqueue("");
        else
        {
            foreach (var sr in subRoots.Select(s => s.Replace('\\', '/').Trim('/')).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (sr.Length == 0) { Enqueue(""); continue; }
                var full = Combine(root, sr);
                if (Directory.Exists(full))
                {
                    var di = new DirectoryInfo(full);
                    if (filter.IncludeFolder(sr, di.Attributes))
                    {
                        entries[sr] = new FileEntry { RelPath = sr, IsDir = true, MTimeUtc = di.LastWriteTimeUtc, Attributes = di.Attributes };
                        Enqueue(sr);
                    }
                }
            }
            if (pending == 0) { queue.CompleteAdding(); return result; }
        }

        void Worker()
        {
            foreach (var rel in queue.GetConsumingEnumerable())
            {
                try
                {
                    if (ct.IsCancellationRequested) continue;
                    var dir = new DirectoryInfo(Combine(root, rel));
                    foreach (var fsi in dir.EnumerateFileSystemInfos("*", Opts))
                    {
                        if (rel.Length == 0 && fsi.Name.Equals(".duosync_archive", StringComparison.OrdinalIgnoreCase)) continue;
                        var childRel = rel.Length == 0 ? fsi.Name : rel + "/" + fsi.Name;
                        var attr = fsi.Attributes;
                        if (fsi is DirectoryInfo)
                        {
                            if (!filter.IncludeFolder(childRel, attr)) { excluded[childRel] = 0; continue; }
                            entries[childRel] = new FileEntry { RelPath = childRel, IsDir = true, MTimeUtc = fsi.LastWriteTimeUtc, Attributes = attr };
                            Enqueue(childRel);
                        }
                        else if (fsi is FileInfo fi)
                        {
                            if (fi.Name.EndsWith(".dstmp", StringComparison.OrdinalIgnoreCase)) continue;
                            FileEntry e;
                            if (transformed)
                            {
                                if (!fi.Name.EndsWith(Container.Extension, StringComparison.OrdinalIgnoreCase)) continue;
                                var logical = childRel[..^Container.Extension.Length];
                                long size;
                                try { size = Container.ReadOriginalSize(fi.FullName); }
                                catch (Exception ex) { errors.Add($"{childRel}: unreadable container ({ex.Message})"); continue; }
                                e = new FileEntry { RelPath = logical, StoredRelPath = childRel, Size = size, MTimeUtc = fi.LastWriteTimeUtc, Attributes = attr };
                            }
                            else
                                e = new FileEntry { RelPath = childRel, Size = fi.Length, MTimeUtc = fi.LastWriteTimeUtc, Attributes = attr };

                            if (filter.IncludeFile(e)) entries[e.RelPath] = e;
                            else excluded[e.RelPath] = 0;
                            var n = Interlocked.Increment(ref found);
                            if (n % 500 == 0) progress?.Invoke(n);
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{(rel.Length == 0 ? "(root)" : rel)}: {ex.Message}");
                    if (rel.Length == 0) result.RootExists = false;
                }
                finally
                {
                    if (Interlocked.Decrement(ref pending) == 0) queue.CompleteAdding();
                }
            }
        }

        var workers = Enumerable.Range(0, Math.Clamp(threads, 1, 64)).Select(_ => Task.Run(Worker)).ToArray();
        Task.WaitAll(workers);
        ct.ThrowIfCancellationRequested();

        foreach (var kv in entries) result.Entries[kv.Key] = kv.Value;
        foreach (var kv in excluded) result.Excluded.Add(kv.Key);
        result.Errors.AddRange(errors);
        progress?.Invoke(found);
        return result;
    }

    /// <summary>Remove directory entries that contain no included files (SkipEmptyFolders option).</summary>
    public static void DropEmptyFolders(ScanResult r)
    {
        var nonEmpty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in r.Entries.Values.Where(e => !e.IsDir))
        {
            var p = e.RelPath;
            int i;
            while ((i = p.LastIndexOf('/')) > 0) { p = p[..i]; if (!nonEmpty.Add(p)) break; }
        }
        foreach (var d in r.Entries.Values.Where(e => e.IsDir && !nonEmpty.Contains(e.RelPath)).ToList())
            r.Entries.Remove(d.RelPath);
    }
}
