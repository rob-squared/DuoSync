using System.Collections.Concurrent;
using DuoSync.Core.Models;
using DuoSync.Core.Scanning;
using DuoSync.Core.State;

namespace DuoSync.Core.Compare;

public enum ItemStatus
{
    Identical, NewInSource, NewInTarget, SourceNewer, TargetNewer, Different,
    DeletedInSource, DeletedInTarget, Conflict, Excluded,
}

public enum SyncAction
{
    None,
    CopyToTarget,
    CopyToSource,
    DeleteTarget,
    DeleteSource,
    /// <summary>Copy to the target, verify, then delete the source file (Move method).</summary>
    MoveToTarget,
    /// <summary>Rename the older version with a "(conflict …)" suffix, then copy both versions to both sides.</summary>
    RenameOlder,
    /// <summary>Contents are identical; only copy the timestamp across.</summary>
    FixTimestampOnTarget,
    FixTimestampOnSource,
    /// <summary>Re-apply permissions/attributes from source to target.</summary>
    RealignPermissions,
}

public enum ItemOutcome { Pending, Done, Skipped, Failed }

public sealed class SyncItem
{
    public required string PairId { get; init; }
    public required string RelPath { get; init; }
    public bool IsDir { get; init; }
    public FileEntry? Source { get; set; }
    public FileEntry? Target { get; set; }
    public ItemStatus Status { get; set; }
    public SyncAction Action { get; set; }
    /// <summary>The action the planner chose (so the UI can reset a manual override).</summary>
    public SyncAction PlannedAction { get; set; }
    public string? Note { get; set; }
    public bool Reviewed { get; set; }
    public ItemOutcome Outcome { get; set; }
    public string? Error { get; set; }
    public int ErrorCode { get; set; }

    public long Bytes => Action switch
    {
        SyncAction.CopyToTarget or SyncAction.MoveToTarget => Source?.Size ?? 0,
        SyncAction.CopyToSource => Target?.Size ?? 0,
        SyncAction.RenameOlder => (Source?.Size ?? 0) + (Target?.Size ?? 0),
        _ => 0,
    };

    public bool IsDelete => Action is SyncAction.DeleteSource or SyncAction.DeleteTarget;
    public bool IsOverwrite => (Action is SyncAction.CopyToTarget or SyncAction.MoveToTarget && Target != null)
                               || (Action == SyncAction.CopyToSource && Source != null);
}

public sealed class PairPlan
{
    public required FolderPair Pair { get; init; }
    public required string SourceRoot { get; init; }
    public required string TargetRoot { get; init; }
    public required ScanResult SourceScan { get; init; }
    public required ScanResult TargetScan { get; init; }
    public PairState? Baseline { get; init; }
    public List<SyncItem> Items { get; } = new();
}

public sealed class Planner
{
    readonly Profile _p;
    readonly TimeSpan _tol;

    public Planner(Profile p)
    {
        _p = p;
        _tol = TimeSpan.FromSeconds(Math.Max(0, p.Comparison.TimestampToleranceSeconds));
    }

    bool TimeEq(DateTime a, DateTime b)
    {
        var d = (a - b).Duration();
        if (d <= _tol) return true;
        if (_p.Comparison.IgnoreDstHourDifference && (d - TimeSpan.FromHours(1)).Duration() <= _tol) return true;
        return false;
    }

    int Newer(DateTime s, DateTime t) => TimeEq(s, t) ? 0 : (s > t ? 1 : -1);

    bool ChangedSince(FileEntry e, long size, long ticks) =>
        e.Size != size || !TimeEq(e.MTimeUtc, new DateTime(ticks, DateTimeKind.Utc));

    /// <summary>Result of comparing two files that both exist.</summary>
    enum Eq { Same, SameContentDifferentTime, Different }

    Eq CompareFiles(PairPlan plan, FileEntry s, FileEntry t, CancellationToken ct)
    {
        bool sizeEq = s.Size == t.Size;
        bool timeEq = TimeEq(s.MTimeUtc, t.MTimeUtc);
        bool attrEq = !_p.Comparison.CompareAttributes ||
            ((s.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden)) == (t.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden)));
        bool transformed = t.StoredRelPath != null;
        var m = transformed && _p.Comparison.Method is CompareMethod.Crc32 or CompareMethod.Sha256 or CompareMethod.SizeTimestampThenCrc
            ? CompareMethod.SizeAndTimestamp : _p.Comparison.Method;

        switch (m)
        {
            case CompareMethod.Size: return sizeEq && attrEq ? Eq.Same : Eq.Different;
            case CompareMethod.Timestamp: return timeEq && attrEq ? Eq.Same : Eq.Different;
            case CompareMethod.SizeAndTimestamp: return sizeEq && timeEq && attrEq ? Eq.Same : Eq.Different;
            case CompareMethod.SizeTimestampThenCrc:
                if (!sizeEq) return Eq.Different;
                if (timeEq) return attrEq ? Eq.Same : Eq.Different;
                return ContentEqual(plan, s, t, HashKind.Crc32, ct) ? Eq.SameContentDifferentTime : Eq.Different;
            case CompareMethod.Crc32:
            case CompareMethod.Sha256:
                if (!sizeEq) return Eq.Different;
                var same = ContentEqual(plan, s, t, m == CompareMethod.Crc32 ? HashKind.Crc32 : HashKind.Sha256, ct);
                if (!same) return Eq.Different;
                return timeEq ? Eq.Same : Eq.SameContentDifferentTime;
        }
        return Eq.Different;
    }

    static bool ContentEqual(PairPlan plan, FileEntry s, FileEntry t, HashKind k, CancellationToken ct)
    {
        try
        {
            var hs = Hasher.Hash(Scanner.Combine(plan.SourceRoot, s.RelPath), k, ct);
            var ht = Hasher.Hash(Scanner.Combine(plan.TargetRoot, t.RelPath), k, ct);
            return hs == ht;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    public void Plan(PairPlan plan, CancellationToken ct, IEnumerable<string>? scope = null)
    {
        var src = plan.SourceScan.Entries;
        var tgt = plan.TargetScan.Entries;
        var baseE = plan.Baseline?.Entries;
        var filter = new FileFilter(_p.Filters);
        var paths = new HashSet<string>(src.Keys, StringComparer.OrdinalIgnoreCase);
        paths.UnionWith(tgt.Keys);
        var scopeList = scope?.Select(s => s.Replace('\\', '/').Trim('/')).ToList();
        if (baseE != null)
            foreach (var k in baseE.Keys)
                if (filter.IncludePathOnly(k) && InScope(k, scopeList)) paths.Add(k);

        var items = new ConcurrentBag<SyncItem>();
        var po = new ParallelOptions { MaxDegreeOfParallelism = NeedsHashing ? Math.Max(1, _p.Comparison.ScanThreads) : 1, CancellationToken = ct };
        Parallel.ForEach(paths, po, rel =>
        {
            src.TryGetValue(rel, out var s);
            tgt.TryGetValue(rel, out var t);
            BaseEntry? b = null;
            baseE?.TryGetValue(rel, out b);
            if (s == null && t == null) return; // only in the old baseline: gone from both sides
            // A path that exists but was excluded by a filter on the other side must never be deleted or overwritten.
            if ((s == null && plan.SourceScan.Excluded.Contains(rel)) || (t == null && plan.TargetScan.Excluded.Contains(rel))) return;
            var item = Decide(plan, rel, s, t, b, ct);
            if (item != null) { item.PlannedAction = item.Action; items.Add(item); }
        });

        plan.Items.AddRange(items.OrderBy(i => i.RelPath, StringComparer.OrdinalIgnoreCase));
    }

    static bool InScope(string rel, List<string>? scope) =>
        scope == null || scope.Any(s => s.Length == 0 || rel.Equals(s, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase));

    bool NeedsHashing => _p.Comparison.Method is CompareMethod.Crc32 or CompareMethod.Sha256 or CompareMethod.SizeTimestampThenCrc;

    SyncItem? Decide(PairPlan plan, string rel, FileEntry? s, FileEntry? t, BaseEntry? b, CancellationToken ct)
    {
        bool isDir = (s ?? t)!.IsDir;
        var item = new SyncItem { PairId = plan.Pair.Id, RelPath = rel, IsDir = isDir, Source = s, Target = t };
        var method = _p.Method;

        // A file on one side and a folder of the same name on the other.
        if (s != null && t != null && s.IsDir != t.IsDir)
        {
            item.Status = ItemStatus.Conflict;
            item.Note = "File on one side, folder on the other";
            return item;
        }

        if (s != null && t != null)
        {
            if (isDir) { item.Status = ItemStatus.Identical; return item; }
            var eq = CompareFiles(plan, s, t, ct);
            if (method == SyncMethod.Move && eq != Eq.Different)
            {
                item.Status = ItemStatus.Identical;
                item.Action = SyncAction.DeleteSource;
                item.Note = "Already in the target — removed from the source";
                return item;
            }
            if (eq == Eq.Same)
            {
                item.Status = ItemStatus.Identical;
                if (_p.Copy.RealignPermissions && !_p.IsTwoWay) item.Action = SyncAction.RealignPermissions;
                return item;
            }
            int newer = Newer(s.MTimeUtc, t.MTimeUtc);
            if (eq == Eq.SameContentDifferentTime)
            {
                item.Status = ItemStatus.Identical;
                item.Note = "Same contents, different timestamps";
                if (_p.Copy.FixTimestampsOnly)
                    item.Action = (_p.IsTwoWay && newer < 0) ? SyncAction.FixTimestampOnSource : SyncAction.FixTimestampOnTarget;
                return item;
            }
            item.Status = newer > 0 ? ItemStatus.SourceNewer : newer < 0 ? ItemStatus.TargetNewer : ItemStatus.Different;

            switch (method)
            {
                case SyncMethod.Synchronize:
                    if (b != null && !b.IsDir && WasOnBoth(b))
                    {
                        bool chS = ChangedSince(s, b.SrcSize, b.SrcTicks);
                        bool chT = ChangedSince(t, b.TgtSize, b.TgtTicks);
                        if (chS && !chT) { item.Action = SyncAction.CopyToTarget; item.Note = "Changed in source"; return item; }
                        if (!chS && chT) { item.Action = SyncAction.CopyToSource; item.Note = "Changed in target"; return item; }
                        return Conflict(item, newer, chS && chT ? "Changed on both sides" : "Differs, no record of the change");
                    }
                    if (newer > 0) item.Action = SyncAction.CopyToTarget;
                    else if (newer < 0) item.Action = SyncAction.CopyToSource;
                    else return Conflict(item, newer, "Same time, different size");
                    return item;
                case SyncMethod.Consolidate:
                    if (newer > 0) item.Action = SyncAction.CopyToTarget;
                    else if (newer < 0) item.Action = SyncAction.CopyToSource;
                    else return Conflict(item, newer, "Same time, different size");
                    return item;
                case SyncMethod.Replicate:
                case SyncMethod.Move:
                    var copy = method == SyncMethod.Move ? SyncAction.MoveToTarget : SyncAction.CopyToTarget;
                    if (newer >= 0 || _p.Copy.OverwriteNewerTarget) item.Action = copy;
                    else item.Note = "Target is newer — not overwritten";
                    return item;
                case SyncMethod.Mirror:
                    item.Action = SyncAction.CopyToTarget;
                    return item;
            }
            return item;
        }

        if (s != null) // only in source
        {
            if (method == SyncMethod.Synchronize && b != null && WasOnBoth(b))
            {
                item.Status = ItemStatus.DeletedInTarget;
                if (!isDir && ChangedSince(s, b.SrcSize, b.SrcTicks))
                {
                    item.Status = ItemStatus.Conflict;
                    item.Action = SyncAction.CopyToTarget;
                    item.Note = "Deleted in target but changed in source — kept and copied back";
                    return item;
                }
                item.Action = SyncAction.DeleteSource;
                return item;
            }
            item.Status = ItemStatus.NewInSource;
            item.Action = method == SyncMethod.Move && !isDir ? SyncAction.MoveToTarget : SyncAction.CopyToTarget;
            return item;
        }

        // only in target
        switch (method)
        {
            case SyncMethod.Synchronize:
                if (b != null && WasOnBoth(b))
                {
                    item.Status = ItemStatus.DeletedInSource;
                    if (!isDir && ChangedSince(t!, b.TgtSize, b.TgtTicks))
                    {
                        item.Status = ItemStatus.Conflict;
                        item.Action = SyncAction.CopyToSource;
                        item.Note = "Deleted in source but changed in target — kept and copied back";
                        return item;
                    }
                    item.Action = SyncAction.DeleteTarget;
                    return item;
                }
                item.Status = ItemStatus.NewInTarget;
                item.Action = SyncAction.CopyToSource;
                return item;
            case SyncMethod.Consolidate:
                item.Status = ItemStatus.NewInTarget;
                item.Action = SyncAction.CopyToSource;
                return item;
            case SyncMethod.Mirror:
                item.Status = ItemStatus.NewInTarget;
                item.Action = SyncAction.DeleteTarget;
                return item;
            default:
                item.Status = ItemStatus.NewInTarget;
                return item;
        }
    }

    static bool WasOnBoth(BaseEntry b) => b.SrcTicks != 0 && b.TgtTicks != 0;

    SyncItem Conflict(SyncItem item, int newer, string note)
    {
        item.Status = ItemStatus.Conflict;
        item.Note = note;
        item.Action = _p.ConflictPolicy switch
        {
            ConflictPolicy.SourceWins => SyncAction.CopyToTarget,
            ConflictPolicy.TargetWins => SyncAction.CopyToSource,
            ConflictPolicy.NewerWins => newer > 0 ? SyncAction.CopyToTarget : newer < 0 ? SyncAction.CopyToSource : SyncAction.None,
            ConflictPolicy.RenameOlder => SyncAction.RenameOlder,
            _ => SyncAction.None,
        };
        return item;
    }
}
