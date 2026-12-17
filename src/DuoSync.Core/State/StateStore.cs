using System.IO.Compression;
using System.Text;
using DuoSync.Core.Scanning;

namespace DuoSync.Core.State;

/// <summary>What both sides looked like for one path when they were last in sync.</summary>
public sealed class BaseEntry
{
    public bool IsDir;
    public long SrcSize, TgtSize;
    public long SrcTicks, TgtTicks;
    public string? TgtStored;
}

/// <summary>
/// The tracking database for one folder pair: the state of every path after the last successful run.
/// Lets two-way sync tell "deleted on the other side" from "new on this side", spot conflicts,
/// and serves as the target snapshot for no-rescan mode.
/// </summary>
public sealed class PairState
{
    public string Source = "", Target = "";
    public DateTime SavedUtc;
    public Dictionary<string, BaseEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    static string FileFor(string profileId, string pairId) =>
        Path.Combine(AppPaths.State, profileId, pairId + ".state.gz");

    public static PairState? Load(string profileId, string pairId, string source, string target)
    {
        var f = FileFor(profileId, pairId);
        if (!File.Exists(f)) return null;
        try
        {
            using var gz = new GZipStream(File.OpenRead(f), CompressionMode.Decompress);
            using var r = new StreamReader(gz, Encoding.UTF8);
            var head = r.ReadLine()?.Split('\t');
            if (head is not { Length: >= 4 } || head[0] != "DUOSYNC-STATE-1") return null;
            var st = new PairState { Source = head[1], Target = head[2], SavedUtc = new DateTime(long.Parse(head[3]), DateTimeKind.Utc) };
            if (!SamePath(st.Source, source) || !SamePath(st.Target, target)) return null; // roots changed → stale
            string? line;
            while ((line = r.ReadLine()) != null)
            {
                var p = line.Split('\t');
                if (p.Length < 6) continue;
                st.Entries[p[0]] = new BaseEntry
                {
                    IsDir = p[1] == "d",
                    SrcSize = long.Parse(p[2]), SrcTicks = long.Parse(p[3]),
                    TgtSize = long.Parse(p[4]), TgtTicks = long.Parse(p[5]),
                    TgtStored = p.Length > 6 && p[6].Length > 0 ? p[6] : null,
                };
            }
            return st;
        }
        catch { return null; }
    }

    static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);

    public void Save(string profileId, string pairId)
    {
        var f = FileFor(profileId, pairId);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        var tmp = f + ".tmp";
        using (var gz = new GZipStream(File.Create(tmp), CompressionLevel.Fastest))
        using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            w.Write("DUOSYNC-STATE-1\t"); w.Write(Source); w.Write('\t'); w.Write(Target); w.Write('\t'); w.WriteLine(DateTime.UtcNow.Ticks);
            foreach (var (k, e) in Entries)
            {
                w.Write(k); w.Write('\t'); w.Write(e.IsDir ? 'd' : 'f'); w.Write('\t');
                w.Write(e.SrcSize); w.Write('\t'); w.Write(e.SrcTicks); w.Write('\t');
                w.Write(e.TgtSize); w.Write('\t'); w.Write(e.TgtTicks); w.Write('\t');
                w.WriteLine(e.TgtStored ?? "");
            }
        }
        File.Move(tmp, f, true);
    }

    public static void Reset(string profileId)
    {
        var d = Path.Combine(AppPaths.State, profileId);
        if (Directory.Exists(d)) Directory.Delete(d, true);
    }

    /// <summary>Build a scan result for the target from this snapshot (no-rescan mode).</summary>
    public ScanResult ToTargetScan()
    {
        var r = new ScanResult { RootExists = true };
        foreach (var (k, e) in Entries)
        {
            if (e.TgtTicks == 0 && !e.IsDir) continue;
            r.Entries[k] = new FileEntry { RelPath = k, IsDir = e.IsDir, Size = e.TgtSize, MTimeUtc = new DateTime(e.TgtTicks, DateTimeKind.Utc), StoredRelPath = e.TgtStored };
        }
        return r;
    }
}
