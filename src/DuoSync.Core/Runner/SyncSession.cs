using System.Text;
using DuoSync.Core.Compare;
using DuoSync.Core.Exec;
using DuoSync.Core.Models;
using DuoSync.Core.Scanning;
using DuoSync.Core.State;

namespace DuoSync.Core.Runner;

public enum RunStatus { Success, Warnings, Failed, Aborted, Cancelled, Skipped }

public sealed class ErrorGroup
{
    public string Code { get; set; } = "";
    public int Count { get; set; }
    public string Example { get; set; } = "";
}

public sealed class RunResult
{
    public string ProfileId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public string Trigger { get; set; } = "Manual";
    public string Node { get; set; } = Environment.MachineName;
    public DateTime StartUtc { get; set; } = DateTime.UtcNow;
    public DateTime EndUtc { get; set; }
    public RunStatus Status { get; set; }
    public string? Message { get; set; }
    public int FilesScannedSource { get; set; }
    public int FilesScannedTarget { get; set; }
    public int Copied { get; set; }
    public int Deleted { get; set; }
    public int Archived { get; set; }
    public int Moved { get; set; }
    public int TimestampsFixed { get; set; }
    public int ConflictsRenamed { get; set; }
    public int UnresolvedConflicts { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public long BytesCopied { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<ErrorGroup> ErrorSummary { get; set; } = new();
    public string? LogFile { get; set; }
    public double Seconds => (EndUtc - StartUtc).TotalSeconds;
    public bool HadChanges => Copied + Deleted + Moved + TimestampsFixed + ConflictsRenamed > 0;
}

/// <summary>Summary shown before executing (the "Status Summary").</summary>
public sealed class PlanSummary
{
    public int ToTarget, ToSource, DeleteTarget, DeleteSource, Moves, Renames, TimestampFixes, Conflicts, Unresolved, Identical, Overwrites, TargetFiles;
    public long BytesToTarget, BytesToSource;
    public List<string> SafetyViolations { get; } = new();
}

/// <summary>
/// One run of a profile: Compare() scans and plans (the preview), Execute() carries the plan out.
/// The GUI calls them separately so the user can review/override; unattended runs call RunAll().
/// </summary>
public sealed class SyncSession : IDisposable
{
    public Profile Profile { get; }
    public List<PairPlan> Plans { get; } = new();
    public RunProgress Progress { get; } = new();
    public PauseGate Pause { get; } = new();
    public RunResult Result { get; }
    public List<string> ScanErrors { get; } = new();
    public event Action<string>? Log;

    readonly StreamWriter? _log;
    readonly object _logLock = new();
    readonly string _trigger;
    IReadOnlyCollection<string>? _scope;

    public IEnumerable<SyncItem> AllItems => Plans.SelectMany(p => p.Items);

    public SyncSession(Profile profile, string trigger = "Manual")
    {
        Profile = profile;
        _trigger = trigger;
        Result = new RunResult { ProfileId = profile.Id, ProfileName = profile.Name, Trigger = trigger };
        if (profile.WriteDetailedLog)
        {
            var dir = Path.Combine(AppPaths.Logs, Sanitize(profile.Name));
            Directory.CreateDirectory(dir);
            Result.LogFile = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HHmmss") + ".log");
            _log = new StreamWriter(Result.LogFile, false, new UTF8Encoding(false)) { AutoFlush = true };
            PruneLogs(dir, 50);
        }
    }

    static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    static void PruneLogs(string dir, int keep)
    {
        foreach (var f in Directory.GetFiles(dir, "*.log").OrderByDescending(f => f).Skip(keep))
            try { File.Delete(f); } catch { }
    }

    public void Write(string line)
    {
        var stamped = $"{DateTime.Now:HH:mm:ss} {line}";
        lock (_logLock) _log?.WriteLine(stamped);
        Log?.Invoke(stamped);
    }

    string? Password => Profile.Transform.Encrypt ? SecretProtector.Unprotect(Profile.Transform.EncryptedPassword) : null;

    /// <summary>Scan both sides of every enabled pair and work out what to do.</summary>
    /// <param name="scope">Relative folders to limit the comparison to (real-time no-rescan). Null = everything.</param>
    public void Compare(CancellationToken ct, IReadOnlyCollection<string>? scope = null)
    {
        _scope = scope;
        Plans.Clear();
        Progress.Phase = "Comparing";
        var planner = new Planner(Profile);
        var filter = new FileFilter(Profile.Filters);
        Write($"=== {Profile.Name} — {Profile.Method} — {(scope == null ? "full compare" : "partial compare: " + string.Join(", ", scope))}");

        foreach (var pair in Profile.Pairs.Where(p => p.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            var src = PathVariables.Expand(pair.Source);
            var tgt = PathVariables.Expand(pair.Target);
            if (PathVariables.IsUnresolved(src) || PathVariables.IsUnresolved(tgt))
                throw new SyncAbortException($"Drive for pair {pair.Label ?? pair.Id} is not connected ({(PathVariables.IsUnresolved(src) ? pair.Source : pair.Target)}).");
            Write($"Pair: {src}  ⇄  {tgt}");

            var baseline = PairState.Load(Profile.Id, pair.Id, src, tgt);
            ScanResult s = null!, t = null!;
            bool useSnapshot = Profile.Comparison.TargetScan == TargetScanMode.UseSnapshot && baseline != null;
            var threads = Math.Max(1, Profile.Comparison.ScanThreads);
            var tasks = new List<Task>
            {
                Task.Run(() => s = Scanner.Scan(src, filter, threads, false, scope, ct)),
                Task.Run(() => t = useSnapshot ? baseline!.ToTargetScan() : Scanner.Scan(tgt, filter, threads, Profile.Transform.Active, scope, ct)),
            };
            Task.WaitAll(tasks.ToArray(), ct);
            if (useSnapshot && scope != null)
            {
                // snapshot holds everything; trim to the scope
                foreach (var k in t.Entries.Keys.Where(k => !scope.Any(sc => k.StartsWith(sc.Trim('/') + "/", StringComparison.OrdinalIgnoreCase) || k.Equals(sc.Trim('/'), StringComparison.OrdinalIgnoreCase))).ToList())
                    t.Entries.Remove(k);
            }
            if (useSnapshot) Write("Target read from snapshot (no rescan).");

            if (!s.RootExists) throw new SyncAbortException($"Source folder not found: {src}");
            if (!t.RootExists)
            {
                if (Profile.IsTwoWay) throw new SyncAbortException($"Target folder not found: {tgt}");
                Write($"Target folder does not exist yet; it will be created: {tgt}");
            }
            if (Profile.Filters.SkipEmptyFolders) { Scanner.DropEmptyFolders(s); Scanner.DropEmptyFolders(t); }

            foreach (var e in s.Errors) { ScanErrors.Add("source " + e); Write("SCAN ERROR source " + e); }
            foreach (var e in t.Errors) { ScanErrors.Add("target " + e); Write("SCAN ERROR target " + e); }
            Result.FilesScannedSource += s.FileCount;
            Result.FilesScannedTarget += t.FileCount;

            var plan = new PairPlan { Pair = pair, SourceRoot = src, TargetRoot = tgt, SourceScan = s, TargetScan = t, Baseline = baseline };
            // Two-way sync must not treat files as deleted when a folder could not be read.
            if (Profile.Method == SyncMethod.Synchronize && (s.Errors.Count > 0 || t.Errors.Count > 0))
                plan = new PairPlan { Pair = pair, SourceRoot = src, TargetRoot = tgt, SourceScan = s, TargetScan = t, Baseline = null };
            planner.Plan(plan, ct, scope);
            Plans.Add(plan);
            Write($"  source {s.FileCount} files, target {t.FileCount} files, {plan.Items.Count(i => i.Action != SyncAction.None)} actions");
        }
        Progress.Phase = "Compared";
    }

    public PlanSummary Summarize()
    {
        var sum = new PlanSummary();
        foreach (var plan in Plans)
        {
            sum.TargetFiles += plan.TargetScan.FileCount;
            foreach (var i in plan.Items)
            {
                if (i.Status == ItemStatus.Conflict) sum.Conflicts++;
                if (i.Status == ItemStatus.Conflict && i.Action == SyncAction.None) sum.Unresolved++;
                if (i.Status == ItemStatus.Identical && i.Action == SyncAction.None) sum.Identical++;
                if (i.IsOverwrite && !i.IsDir) sum.Overwrites++;
                switch (i.Action)
                {
                    case SyncAction.CopyToTarget: sum.ToTarget++; sum.BytesToTarget += i.Bytes; break;
                    case SyncAction.MoveToTarget: sum.Moves++; sum.BytesToTarget += i.Bytes; break;
                    case SyncAction.CopyToSource: sum.ToSource++; sum.BytesToSource += i.Bytes; break;
                    case SyncAction.DeleteTarget: if (!i.IsDir) sum.DeleteTarget++; break;
                    case SyncAction.DeleteSource: if (!i.IsDir) sum.DeleteSource++; break;
                    case SyncAction.RenameOlder: sum.Renames++; sum.BytesToTarget += i.Bytes; break;
                    case SyncAction.FixTimestampOnSource or SyncAction.FixTimestampOnTarget: sum.TimestampFixes++; break;
                }
            }
        }
        var s = Profile.Safety;
        int deletes = sum.DeleteTarget + sum.DeleteSource;
        if (s.MaxDeletes > 0 && deletes > s.MaxDeletes)
            sum.SafetyViolations.Add($"{deletes} files would be deleted (limit {s.MaxDeletes}).");
        if (s.MaxDeletePercent > 0 && sum.TargetFiles > 10 && sum.DeleteTarget * 100.0 / sum.TargetFiles > s.MaxDeletePercent)
            sum.SafetyViolations.Add($"{sum.DeleteTarget} of {sum.TargetFiles} target files ({sum.DeleteTarget * 100.0 / sum.TargetFiles:F0}%) would be deleted (limit {s.MaxDeletePercent}%).");
        if (s.MaxOverwrites > 0 && sum.Overwrites > s.MaxOverwrites)
            sum.SafetyViolations.Add($"{sum.Overwrites} existing files would be overwritten (limit {s.MaxOverwrites}).");
        if (s.AbortIfSourceEmpty)
            foreach (var plan in Plans)
                if (plan.SourceScan.FileCount == 0 && plan.TargetScan.FileCount > 0 && _scope == null)
                    sum.SafetyViolations.Add($"Source {plan.SourceRoot} is empty but the target has {plan.TargetScan.FileCount} files (is a drive missing?).");
        return sum;
    }

    /// <summary>Carry out the plan (including any manual overrides) and update the tracking database.</summary>
    public RunResult Execute(CancellationToken ct)
    {
        Progress.Phase = "Copying";
        var actionable = AllItems.Where(i => i.Action != SyncAction.None).ToList();
        Progress.FilesTotal = actionable.Count;
        Progress.BytesTotal = actionable.Sum(i => i.Bytes);
        var throttle = new Throttle(Profile.Copy.BandwidthLimitKBps);
        using var shadow = Profile.Copy.UseShadowCopyForLockedFiles && OperatingSystem.IsWindows() ? new ShadowCopies(Write) : null;
        var stats = new List<ExecStats>();
        try
        {
            foreach (var plan in Plans)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(plan.TargetRoot);
                if (!plan.Items.Any(i => i.Action != SyncAction.None)) { SaveBaseline(plan); continue; }
                var ex = new Executor(Profile, plan, Password, Write, Progress, Pause, throttle, shadow);
                try { ex.Run(plan.Items, ct); }
                finally { stats.Add(ex.Stats); SaveBaseline(plan); }
            }
            Result.Status = RunStatus.Success;
        }
        catch (OperationCanceledException)
        {
            Result.Status = RunStatus.Cancelled;
            Result.Message = "Stopped by user.";
            Write("Run stopped by user.");
        }
        Collect(stats);
        Progress.Phase = "Done";
        return Result;
    }

    void Collect(List<ExecStats> stats)
    {
        foreach (var s in stats)
        {
            Result.Copied += s.Copied; Result.Deleted += s.Deleted; Result.Archived += s.Archived; Result.Moved += s.Moved;
            Result.TimestampsFixed += s.TimestampsFixed; Result.ConflictsRenamed += s.Renamed; Result.Failed += s.Failed;
            Result.Skipped += s.Skipped; Result.BytesCopied += s.BytesCopied;
        }
        Result.UnresolvedConflicts = AllItems.Count(i => i.Status == ItemStatus.Conflict && i.Action == SyncAction.None);
        var failed = AllItems.Where(i => i.Outcome == ItemOutcome.Failed).ToList();
        Result.Errors = ScanErrors.Concat(failed.Select(i => $"{i.Action} {i.RelPath}: {i.Error}")).Take(500).ToList();
        Result.ErrorSummary = failed.GroupBy(i => ErrorCodeName(i.ErrorCode))
            .Select(g => new ErrorGroup { Code = g.Key, Count = g.Count(), Example = $"{g.First().RelPath}: {g.First().Error}" })
            .OrderByDescending(g => g.Count).ToList();
        if (Result.Status == RunStatus.Success && (Result.Failed > 0 || ScanErrors.Count > 0 || Result.UnresolvedConflicts > 0))
            Result.Status = Result.Failed > 0 ? RunStatus.Failed : RunStatus.Warnings;
        Result.EndUtc = DateTime.UtcNow;
        Write($"Finished: {Result.Status}. Copied {Result.Copied} ({FormatBytes(Result.BytesCopied)}), deleted {Result.Deleted}, moved {Result.Moved}, failed {Result.Failed}, unresolved conflicts {Result.UnresolvedConflicts}, {Result.Seconds:F1}s");
    }

    public static string ErrorCodeName(int hresult)
    {
        int code = hresult & 0xFFFF;
        return code switch
        {
            2 or 3 => $"{code} (not found)",
            5 => "5 (access denied)",
            32 => "32 (file in use)",
            33 => "33 (file locked)",
            39 or 112 => $"{code} (disk full)",
            53 or 64 or 67 => $"{code} (network path unavailable)",
            206 => "206 (path too long)",
            _ => $"0x{hresult:X8}",
        };
    }

    public static string FormatBytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:F1} MB",
        _ => $"{b / 1024.0 / 1024 / 1024:F2} GB",
    };

    /// <summary>Record the state of both sides after the run, for change/deletion tracking next time.</summary>
    void SaveBaseline(PairPlan plan)
    {
        var old = plan.Baseline ?? PairState.Load(Profile.Id, plan.Pair.Id, plan.SourceRoot, plan.TargetRoot);
        var st = new PairState { Source = plan.SourceRoot, Target = plan.TargetRoot };
        if (old != null && _scope != null)
            foreach (var (k, e) in old.Entries)
                if (!_scope.Any(sc => k.Equals(sc.Trim('/'), StringComparison.OrdinalIgnoreCase) || k.StartsWith(sc.Trim('/') + "/", StringComparison.OrdinalIgnoreCase)))
                    st.Entries[k] = e;

        var src = plan.SourceScan.Entries; var tgt = plan.TargetScan.Entries;
        var items = plan.Items.ToDictionary(i => i.RelPath, StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(src.Keys, StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(tgt.Keys);
        foreach (var k in keys)
        {
            src.TryGetValue(k, out var s);
            tgt.TryGetValue(k, out var t);
            items.TryGetValue(k, out var it);
            if (it != null && it.Outcome == ItemOutcome.Done)
            {
                switch (it.Action)
                {
                    case SyncAction.CopyToTarget:
                        t = new FileEntry { RelPath = k, IsDir = s!.IsDir, Size = s.Size, MTimeUtc = s.MTimeUtc, StoredRelPath = Profile.Transform.Active && !s.IsDir ? k + Transform.Container.Extension : null }; break;
                    case SyncAction.MoveToTarget:
                        t = new FileEntry { RelPath = k, Size = s!.Size, MTimeUtc = s.MTimeUtc, StoredRelPath = Profile.Transform.Active ? k + Transform.Container.Extension : null }; s = null; break;
                    case SyncAction.CopyToSource: s = new FileEntry { RelPath = k, IsDir = t!.IsDir, Size = t.Size, MTimeUtc = t.MTimeUtc }; break;
                    case SyncAction.DeleteTarget: t = null; break;
                    case SyncAction.DeleteSource: s = null; break;
                    case SyncAction.FixTimestampOnTarget: t = new FileEntry { RelPath = k, Size = t!.Size, MTimeUtc = s!.MTimeUtc, StoredRelPath = t.StoredRelPath }; break;
                    case SyncAction.FixTimestampOnSource: s = new FileEntry { RelPath = k, Size = s!.Size, MTimeUtc = t!.MTimeUtc }; break;
                    case SyncAction.RenameOlder:
                        var nw = s!.MTimeUtc > t!.MTimeUtc ? s : t;
                        s = new FileEntry { RelPath = k, Size = nw.Size, MTimeUtc = nw.MTimeUtc };
                        t = new FileEntry { RelPath = k, Size = nw.Size, MTimeUtc = nw.MTimeUtc };
                        break;
                }
            }
            else if (it != null && it.Status == ItemStatus.Conflict && it.Action == SyncAction.None || it?.Outcome == ItemOutcome.Failed)
            {
                // keep the previous record so the conflict/failure is detected again
                if (old != null && old.Entries.TryGetValue(k, out var prev)) st.Entries[k] = prev;
                continue;
            }
            if (s == null && t == null) continue;
            st.Entries[k] = new BaseEntry
            {
                IsDir = (s ?? t)!.IsDir,
                SrcSize = s?.Size ?? 0, SrcTicks = s != null ? Math.Max(1, s.MTimeUtc.Ticks) : 0,
                TgtSize = t?.Size ?? 0, TgtTicks = t != null ? Math.Max(1, t.MTimeUtc.Ticks) : 0,
                TgtStored = t?.StoredRelPath,
            };
        }
        try { st.Save(Profile.Id, plan.Pair.Id); }
        catch (Exception ex) { Write("Could not save tracking database: " + ex.Message); }
    }

    public void Abort(string message, RunStatus status = RunStatus.Aborted)
    {
        Result.Status = status;
        Result.Message = message;
        Result.EndUtc = DateTime.UtcNow;
        Write($"ABORTED: {message}");
    }

    public void Dispose() { lock (_logLock) _log?.Dispose(); }
}

public sealed class SyncAbortException(string message) : Exception(message);
