using System.Collections.Concurrent;
using System.Globalization;
using DuoSync.Core.Models;
using DuoSync.Core.Runner;
using DuoSync.Core.Scanning;

namespace DuoSync.Core.Engine;

public enum ProfileState { Idle, Waiting, Queued, Running, Paused, Disabled }

public sealed class ProfileStatus
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Method { get; set; } = "";
    public string Schedule { get; set; } = "";
    public ProfileState State { get; set; }
    public string Node { get; set; } = Environment.MachineName;
    public bool Remote { get; set; }
    public bool Stale { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public string? LastStatus { get; set; }
    public string? LastMessage { get; set; }
    public int LastCopied { get; set; }
    public int LastFailed { get; set; }
    public DateTime? NextRunUtc { get; set; }
    public double Progress { get; set; }
    public string? Phase { get; set; }
    public List<string> ActiveFiles { get; set; } = new();
    public int PendingChanges { get; set; }
    public bool Alert { get; set; }
}

/// <summary>
/// Background scheduler (the "engine"): interval/daily/weekly schedules, real-time folder monitoring,
/// run-at-startup/shutdown, run when a drive or share appears, run conditions, retries, chains, history.
/// Embedded in the desktop app and also run headless by "duosync-cli engine" (as a Windows scheduled task or macOS LaunchAgent).
/// </summary>
public sealed class SyncEngine : IDisposable
{
    sealed class Runtime
    {
        public required Profile Profile;
        public ProfileState State = ProfileState.Idle;
        public SyncSession? Session;
        public CancellationTokenSource? Cts;
        public DateTime? NextRun;
        public int Retries;
        public DateTime? RetryAt;
        public RunResult? Last;
        public readonly List<FileSystemWatcher> Watchers = new();
        public readonly HashSet<string> PendingDirs = new(StringComparer.OrdinalIgnoreCase);
        public bool PendingFull;
        public DateTime LastChangeUtc;
        public bool? PathsAvailable;
        public bool AlertRaised;
        public string? WaitReason;
    }

    readonly ConcurrentDictionary<string, Runtime> _rt = new();
    readonly ConcurrentQueue<(string id, string trigger, IReadOnlyCollection<string>? scope)> _queue = new();
    readonly object _lock = new();
    readonly CancellationTokenSource _stop = new();
    Timer? _timer;
    DateTime _lastPathCheck = DateTime.MinValue, _lastPush = DateTime.MinValue;
    int _running;
    public AppSettings Settings { get; private set; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public ConcurrentDictionary<string, (DateTime receivedUtc, List<ProfileStatus> profiles)> RemoteNodes { get; } = new();

    public event Action<string>? Log;
    public event Action? Changed;
    public event Action<RunResult>? RunFinished;
    /// <summary>Detailed per-file log lines of running profiles (profile id, line).</summary>
    public event Action<string, string>? SessionLog;
    public event Action? ShutdownRequested;

    public SyncEngine(AppSettings? settings = null)
    {
        Settings = settings ?? AppSettings.Load();
        Reload();
    }

    void Say(string s)
    {
        Log?.Invoke($"{DateTime.Now:HH:mm:ss} {s}");
    }

    public void Reload(AppSettings? settings = null)
    {
        if (settings != null) Settings = settings;
        var profiles = ProfileStore.LoadAll();
        lock (_lock)
        {
            foreach (var id in _rt.Keys.Except(profiles.Select(p => p.Id)).ToList())
                if (_rt.TryRemove(id, out var gone)) { StopWatching(gone); gone.Cts?.Cancel(); }
            foreach (var p in profiles)
            {
                var rt = _rt.GetOrAdd(p.Id, _ => new Runtime { Profile = p, Last = History.For(p.Id).FirstOrDefault() });
                rt.Profile = p;
                if (rt.State != ProfileState.Running && rt.State != ProfileState.Queued)
                    rt.State = p.Paused ? ProfileState.Disabled : ProfileState.Idle;
                rt.NextRun = ComputeNext(rt, DateTime.Now);
                StopWatching(rt);
                if (!p.Paused && p.Schedule.Kind == ScheduleKind.RealTime) StartWatching(rt);
            }
        }
        Changed?.Invoke();
    }

    public void Start()
    {
        foreach (var rt in _rt.Values.Where(r => !r.Profile.Paused && r.Profile.Schedule.RunAtStartup))
            Enqueue(rt.Profile.Id, "Startup");
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Say("Engine started.");
    }

    // ───────────── public control ─────────────

    public void RunNow(string idOrName, string trigger = "Manual")
    {
        var rt = Find(idOrName) ?? throw new KeyNotFoundException("No such profile: " + idOrName);
        Enqueue(rt.Profile.Id, trigger);
    }

    public bool Stop(string idOrName)
    {
        var rt = Find(idOrName); if (rt == null) return false;
        rt.Cts?.Cancel();
        if (rt.State == ProfileState.Queued) rt.State = ProfileState.Idle;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Pause a running profile mid-copy (resume continues where it left off).</summary>
    public bool PauseRun(string idOrName, bool pause)
    {
        var rt = Find(idOrName); if (rt?.Session == null) return false;
        if (pause) rt.Session.Pause.Pause(); else rt.Session.Pause.Resume();
        rt.State = pause ? ProfileState.Paused : ProfileState.Running;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Enable/disable (pause the schedule of) a profile without changing its settings.</summary>
    public bool SetEnabled(string idOrName, bool enabled)
    {
        var rt = Find(idOrName); if (rt == null) return false;
        rt.Profile.Paused = !enabled;
        ProfileStore.Save(rt.Profile);
        Reload();
        return true;
    }

    public void RequestShutdown() => ShutdownRequested?.Invoke();

    Runtime? Find(string idOrName) =>
        _rt.TryGetValue(idOrName, out var r) ? r : _rt.Values.FirstOrDefault(x => string.Equals(x.Profile.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    public SyncSession? CurrentSession(string id) => _rt.TryGetValue(id, out var r) ? r.Session : null;

    public List<ProfileStatus> Status()
    {
        var list = _rt.Values.Select(ToStatus).OrderBy(s => s.Category).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var (node, data) in RemoteNodes)
        {
            bool stale = DateTime.UtcNow - data.receivedUtc > TimeSpan.FromMinutes(5);
            foreach (var p in data.profiles) { p.Remote = true; p.Stale = stale; p.Node = node; list.Add(p); }
        }
        return list;
    }

    ProfileStatus ToStatus(Runtime r)
    {
        var p = r.Profile;
        var st = new ProfileStatus
        {
            Id = p.Id, Name = p.Name, Category = p.Category, Method = p.Method.ToString(),
            Schedule = Describe(p.Schedule), State = r.State, Node = Settings.NodeName,
            LastRunUtc = r.Last?.StartUtc, LastStatus = r.Last?.Status.ToString(), LastMessage = r.Last?.Message ?? r.WaitReason,
            LastCopied = r.Last?.Copied ?? 0, LastFailed = r.Last?.Failed ?? 0,
            NextRunUtc = r.NextRun?.ToUniversalTime(), Alert = r.AlertRaised,
        };
        lock (r.PendingDirs) st.PendingChanges = r.PendingDirs.Count + (r.PendingFull ? 1 : 0);
        if (r.Session != null)
        {
            st.Progress = Math.Round(r.Session.Progress.Percent, 1);
            st.Phase = r.Session.Progress.Phase;
            st.ActiveFiles = r.Session.Progress.Active.Values.Select(a => $"{a.Path} ({a.Percent:F0}%)").Take(16).ToList();
        }
        return st;
    }

    public static string Describe(ScheduleSettings s)
    {
        var parts = new List<string>();
        parts.Add(s.Kind switch
        {
            ScheduleKind.Interval => s.IntervalMinutes % 1440 == 0 ? $"Every {s.IntervalMinutes / 1440} day(s)" : s.IntervalMinutes % 60 == 0 ? $"Every {s.IntervalMinutes / 60} h" : $"Every {s.IntervalMinutes} min",
            ScheduleKind.Daily => $"Daily at {s.TimeOfDay}",
            ScheduleKind.Weekly => $"{string.Join(",", s.Days.Select(d => d.ToString()[..3]))} at {s.TimeOfDay}",
            ScheduleKind.RealTime => $"Real-time ({s.RealTimeDelaySeconds}s delay)",
            _ => "Manual",
        });
        if (s.RunAtStartup) parts.Add("startup");
        if (s.RunAtShutdown) parts.Add("shutdown");
        if (s.RunWhenPathAppears) parts.Add("when drive appears");
        return string.Join(" + ", parts);
    }

    // ───────────── scheduling ─────────────

    static DateTime? ComputeNext(Runtime r, DateTime nowLocal)
    {
        var s = r.Profile.Schedule;
        if (r.Profile.Paused) return null;
        switch (s.Kind)
        {
            case ScheduleKind.Interval:
                var lastEnd = r.Last?.EndUtc.ToLocalTime();
                var baseTime = lastEnd is { } le && le > nowLocal.AddMinutes(-s.IntervalMinutes * 3) ? le : nowLocal;
                return baseTime.AddMinutes(Math.Max(1, s.IntervalMinutes));
            case ScheduleKind.Daily:
            case ScheduleKind.Weekly:
                if (!TimeSpan.TryParse(s.TimeOfDay, CultureInfo.InvariantCulture, out var tod)) tod = TimeSpan.FromHours(2);
                for (int d = 0; d < 8; d++)
                {
                    var cand = nowLocal.Date.AddDays(d) + tod;
                    if (cand <= nowLocal) continue;
                    if (s.Kind == ScheduleKind.Weekly && !s.Days.Contains(cand.DayOfWeek)) continue;
                    return cand;
                }
                return null;
            default: return null;
        }
    }

    string? ConditionsBlock(Profile p, bool scheduled)
    {
        var s = p.Schedule;
        var now = DateTime.Now;
        if (scheduled && s.ExcludedHours.Contains(now.Hour)) return $"excluded hour {now.Hour}:00";
        if (scheduled && s.Kind == ScheduleKind.Interval && s.Days.Count > 0 && s.Days.Count < 7 && !s.Days.Contains(now.DayOfWeek)) return "excluded day";
        if (s.SkipOnBattery || s.MinBatteryPercent > 0)
        {
            var (onBatt, pct) = SystemInfo.Battery();
            if (s.SkipOnBattery && onBatt) return "running on battery";
            if (onBatt && pct < s.MinBatteryPercent) return $"battery {pct}% below {s.MinBatteryPercent}%";
        }
        if (!string.IsNullOrWhiteSpace(s.RequireIpPrefix) && !SystemInfo.IpAddresses().Any(ip => ip.StartsWith(s.RequireIpPrefix.Trim(), StringComparison.OrdinalIgnoreCase)))
            return $"no IP address matching {s.RequireIpPrefix}";
        if (!string.IsNullOrWhiteSpace(s.RequireFileExists) && !File.Exists(PathVariables.Expand(s.RequireFileExists)) && !Directory.Exists(PathVariables.Expand(s.RequireFileExists)))
            return $"{s.RequireFileExists} does not exist";
        if (!string.IsNullOrWhiteSpace(s.RequireProcessNotRunning) && SystemInfo.ProcessRunning(s.RequireProcessNotRunning))
            return $"{s.RequireProcessNotRunning} is running";
        return null;
    }

    static bool PathsAvailable(Profile p)
    {
        foreach (var pair in p.Pairs.Where(x => x.Enabled))
        {
            var a = PathVariables.Expand(pair.Source); var b = PathVariables.Expand(pair.Target);
            if (PathVariables.IsUnresolved(a) || PathVariables.IsUnresolved(b)) return false;
            if (!Directory.Exists(a)) return false;
            var tparent = Path.GetDirectoryName(b.TrimEnd('/', '\\'));
            if (!Directory.Exists(b) && (tparent == null || !Directory.Exists(tparent))) return false;
        }
        return true;
    }

    void Tick()
    {
        try
        {
            var now = DateTime.Now;
            bool checkPaths = DateTime.UtcNow - _lastPathCheck > TimeSpan.FromSeconds(15);
            if (checkPaths) _lastPathCheck = DateTime.UtcNow;

            foreach (var r in _rt.Values)
            {
                var p = r.Profile;
                if (p.Paused || r.State is ProfileState.Running or ProfileState.Queued or ProfileState.Paused) continue;
                var s = p.Schedule;

                if (checkPaths && s.RunWhenPathAppears)
                {
                    var avail = PathsAvailable(p);
                    if (avail && r.PathsAvailable == false) { Say($"{p.Name}: folders became available."); Enqueue(p.Id, "Drive/share connected"); }
                    r.PathsAvailable = avail;
                }

                if (r.RetryAt is { } ra && DateTime.UtcNow >= ra)
                {
                    r.RetryAt = null;
                    Enqueue(p.Id, $"Retry {r.Retries}");
                    continue;
                }

                if (r.NextRun is { } nr && now >= nr)
                {
                    var block = ConditionsBlock(p, true);
                    if (block != null)
                    {
                        if (r.WaitReason != block) Say($"{p.Name}: waiting — {block}");
                        r.WaitReason = block; r.State = ProfileState.Waiting;
                        if (s.Kind != ScheduleKind.Interval) r.NextRun = ComputeNext(r, now); // daily: skip to next slot
                        continue;
                    }
                    r.WaitReason = null;
                    Enqueue(p.Id, "Schedule");
                    continue;
                }

                if (s.Kind == ScheduleKind.RealTime)
                {
                    bool due;
                    lock (r.PendingDirs) due = (r.PendingDirs.Count > 0 || r.PendingFull) && DateTime.UtcNow - r.LastChangeUtc >= TimeSpan.FromSeconds(Math.Max(1, s.RealTimeDelaySeconds));
                    if (due && ConditionsBlock(p, true) is not { } blk)
                    {
                        IReadOnlyCollection<string>? scope;
                        lock (r.PendingDirs)
                        {
                            scope = r.PendingFull || !s.RealTimeNoRescan ? null : Collapse(r.PendingDirs);
                            r.PendingDirs.Clear(); r.PendingFull = false;
                        }
                        Enqueue(p.Id, "Real-time change", scope);
                    }
                }

                if (s.AlertIfNotRunMinutes > 0 && !r.AlertRaised)
                {
                    var last = History.LastSuccess(p.Id)?.EndUtc ?? StartedUtc;
                    if (DateTime.UtcNow - last > TimeSpan.FromMinutes(s.AlertIfNotRunMinutes))
                    {
                        r.AlertRaised = true;
                        var msg = $"Profile '{p.Name}' has not completed successfully for over {s.AlertIfNotRunMinutes} minutes.";
                        Say("ALERT " + msg);
                        if (Settings.WriteSystemLog) SystemInfo.SystemLog(msg, true);
                        Changed?.Invoke();
                    }
                }
            }
            Pump();
            if (!string.IsNullOrWhiteSpace(Settings.PushToUrl) && DateTime.UtcNow - _lastPush > TimeSpan.FromSeconds(30))
            {
                _lastPush = DateTime.UtcNow;
                _ = Task.Run(Push);
            }
        }
        catch (Exception ex) { Say("Scheduler error: " + ex.Message); }
    }

    static List<string> Collapse(IEnumerable<string> dirs)
    {
        var sorted = dirs.Select(d => d.Trim('/')).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d.Length).ToList();
        var result = new List<string>();
        foreach (var d in sorted)
            if (!result.Any(r => r.Length == 0 || d.Equals(r, StringComparison.OrdinalIgnoreCase) || d.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase)))
                result.Add(d);
        return result;
    }

    void Enqueue(string id, string trigger, IReadOnlyCollection<string>? scope = null)
    {
        if (!_rt.TryGetValue(id, out var r)) return;
        lock (_lock)
        {
            if (r.State is ProfileState.Queued or ProfileState.Running or ProfileState.Paused)
            {
                // already busy: remember real-time changes for the next pass
                if (scope != null) lock (r.PendingDirs) { foreach (var d in scope) r.PendingDirs.Add(d); r.LastChangeUtc = DateTime.UtcNow; }
                else if (trigger == "Real-time change") lock (r.PendingDirs) r.PendingFull = true;
                return;
            }
            r.State = ProfileState.Queued;
            _queue.Enqueue((id, trigger, scope));
        }
        Changed?.Invoke();
        Pump();
    }

    void Pump()
    {
        while (Volatile.Read(ref _running) < Math.Max(1, Settings.MaxConcurrentProfiles) && _queue.TryDequeue(out var job))
        {
            if (!_rt.TryGetValue(job.id, out var r) || r.State != ProfileState.Queued) continue;
            Interlocked.Increment(ref _running);
            r.State = ProfileState.Running;
            r.Cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var j = job;
            Task.Run(() => Execute(r, j.trigger, j.scope));
        }
    }

    void Execute(Runtime r, string trigger, IReadOnlyCollection<string>? scope)
    {
        var p = r.Profile.Clone();
        Say($"▶ {p.Name} ({trigger})");
        Changed?.Invoke();
        RunResult result;
        try
        {
            result = ProfileRunner.Run(p, trigger, r.Cts!.Token, scope, s =>
            {
                r.Session = s;
                s.Log += line => SessionLog?.Invoke(p.Id, line);
            });
        }
        catch (Exception ex)
        {
            result = new RunResult { ProfileId = p.Id, ProfileName = p.Name, Trigger = trigger, Status = RunStatus.Failed, Message = ex.Message, EndUtc = DateTime.UtcNow };
            History.Add(result);
        }
        finally
        {
            r.Session = null;
            Interlocked.Decrement(ref _running);
        }

        r.Last = result;
        r.State = r.Profile.Paused ? ProfileState.Disabled : ProfileState.Idle;
        r.NextRun = ComputeNext(r, DateTime.Now);
        bool ok = result.Status is RunStatus.Success or RunStatus.Warnings;
        if (ok) { r.Retries = 0; r.AlertRaised = false; }
        else if (result.Status != RunStatus.Cancelled && p.Schedule.RetryAfterMinutes > 0 && r.Retries < p.Schedule.MaxRetries)
        {
            r.Retries++;
            r.RetryAt = DateTime.UtcNow.AddMinutes(p.Schedule.RetryAfterMinutes);
            Say($"{p.Name}: will retry in {p.Schedule.RetryAfterMinutes} min (attempt {r.Retries}/{p.Schedule.MaxRetries}).");
        }
        Say($"■ {p.Name}: {result.Status} — copied {result.Copied}, deleted {result.Deleted}, failed {result.Failed}{(result.Message != null ? " — " + result.Message : "")}");
        if (Settings.WriteSystemLog) SystemInfo.SystemLog($"{p.Name}: {result.Status}. {result.Message}", !ok);
        RunFinished?.Invoke(result);
        Changed?.Invoke();

        if (ok || !p.Schedule.ChainOnlyOnSuccess)
            foreach (var next in p.Schedule.ChainNext)
            {
                var n = Find(next);
                if (n != null && n.Profile.Id != p.Id) Enqueue(n.Profile.Id, "Chain from " + p.Name);
            }
        Pump();
    }

    // ───────────── real-time monitoring ─────────────

    void StartWatching(Runtime r)
    {
        var p = r.Profile;
        foreach (var pair in p.Pairs.Where(x => x.Enabled))
        {
            AddWatcher(r, PathVariables.Expand(pair.Source));
            if (p.IsTwoWay && p.Schedule.WatchTarget) AddWatcher(r, PathVariables.Expand(pair.Target));
        }
    }

    void AddWatcher(Runtime r, string root)
    {
        if (!Directory.Exists(root)) { Say($"{r.Profile.Name}: cannot watch {root} (not available)"); return; }
        try
        {
            var w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            void OnEvent(string fullPath)
            {
                var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
                if (rel.StartsWith(".duosync_archive", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".dstmp", StringComparison.OrdinalIgnoreCase)) return;
                var dir = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
                lock (r.PendingDirs) { r.PendingDirs.Add(dir); r.LastChangeUtc = DateTime.UtcNow; }
            }
            w.Created += (_, e) => OnEvent(e.FullPath);
            w.Changed += (_, e) => OnEvent(e.FullPath);
            w.Deleted += (_, e) => OnEvent(e.FullPath);
            w.Renamed += (_, e) => { OnEvent(e.OldFullPath); OnEvent(e.FullPath); };
            w.Error += (_, _) => { lock (r.PendingDirs) { r.PendingFull = true; r.LastChangeUtc = DateTime.UtcNow; } };
            w.EnableRaisingEvents = true;
            r.Watchers.Add(w);
        }
        catch (Exception ex) { Say($"{r.Profile.Name}: watch failed for {root}: {ex.Message}"); }
    }

    static void StopWatching(Runtime r)
    {
        foreach (var w in r.Watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
        r.Watchers.Clear();
    }

    // ───────────── shutdown & push ─────────────

    /// <summary>Run every "at shutdown" profile synchronously (call when the app/session is ending).</summary>
    public void RunShutdownProfiles(TimeSpan timeout)
    {
        var list = _rt.Values.Where(r => !r.Profile.Paused && r.Profile.Schedule.RunAtShutdown).ToList();
        if (list.Count == 0) return;
        using var cts = new CancellationTokenSource(timeout);
        foreach (var r in list)
        {
            Say($"Shutdown run: {r.Profile.Name}");
            try { ProfileRunner.Run(r.Profile.Clone(), "Shutdown", cts.Token); } catch { }
        }
    }

    async Task Push()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var body = Json.Serialize(new { node = Settings.NodeName, profiles = _rt.Values.Select(ToStatus).ToList() });
            var req = new HttpRequestMessage(HttpMethod.Post, Settings.PushToUrl!.TrimEnd('/') + "/api/push")
            { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            var pw = SecretProtector.Unprotect(Settings.PushPasswordProtected);
            if (pw.Length > 0) req.Headers.Authorization = new("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("duosync:" + pw)));
            await http.SendAsync(req);
        }
        catch (Exception ex) { Say("Push to central engine failed: " + ex.Message); }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stop.Cancel();
        foreach (var r in _rt.Values) StopWatching(r);
    }
}
