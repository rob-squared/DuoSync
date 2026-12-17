using System.Globalization;
using System.Text;
using DuoSync.Core.Compare;
using DuoSync.Core.Exec;
using DuoSync.Core.Models;

namespace DuoSync.Core.Runner;

public static class History
{
    static readonly object Lock = new();
    public const int PerProfile = 15;

    static string FileFor(string id) => Path.Combine(AppPaths.History, id + ".json");
    static string AllFile => Path.Combine(AppPaths.History, "_all.json");

    public static List<RunResult> For(string profileId)
    {
        lock (Lock)
        {
            try { return File.Exists(FileFor(profileId)) ? Json.Deserialize<List<RunResult>>(File.ReadAllText(FileFor(profileId))) ?? new() : new(); }
            catch { return new(); }
        }
    }

    public static List<RunResult> All()
    {
        lock (Lock)
        {
            try { return File.Exists(AllFile) ? Json.Deserialize<List<RunResult>>(File.ReadAllText(AllFile)) ?? new() : new(); }
            catch { return new(); }
        }
    }

    public static void Add(RunResult r)
    {
        var slim = Json.Clone(r);
        if (slim.Errors.Count > 20) slim.Errors = slim.Errors.Take(20).ToList();
        lock (Lock)
        {
            var list = For(r.ProfileId);
            list.Insert(0, slim);
            Json.WriteFileAtomic(FileFor(r.ProfileId), Json.Serialize(list.Take(PerProfile).ToList()));
            var all = All();
            all.Insert(0, slim);
            Json.WriteFileAtomic(AllFile, Json.Serialize(all.Take(1000).ToList()));
        }
    }

    public static RunResult? LastSuccess(string profileId) =>
        For(profileId).FirstOrDefault(r => r.Status is RunStatus.Success or RunStatus.Warnings);
}

public static class ProfileRunner
{
    /// <summary>Run a profile start to finish without user interaction (scheduler, CLI, real-time).</summary>
    public static RunResult Run(Profile profile, string trigger, CancellationToken ct,
        IReadOnlyCollection<string>? scope = null, Action<SyncSession>? onSession = null, bool dryRun = false)
    {
        using var session = new SyncSession(profile, trigger);
        onSession?.Invoke(session);

        var problems = profile.Validate().ToList();
        if (problems.Count > 0) { session.Abort(string.Join(" ", problems)); return Finish(session, runPost: false); }

        if (!RunPre(session)) return Finish(session, runPost: false);

        try { session.Compare(ct, scope); }
        catch (SyncAbortException ex) { session.Abort(ex.Message); return Finish(session); }
        catch (OperationCanceledException) { session.Abort("Stopped by user.", RunStatus.Cancelled); return Finish(session); }
        catch (Exception ex) { session.Abort("Compare failed: " + ex.Message, RunStatus.Failed); return Finish(session); }

        var sum = session.Summarize();
        if (sum.SafetyViolations.Count > 0)
        {
            session.Abort("Safety limit reached: " + string.Join(" ", sum.SafetyViolations));
            return Finish(session);
        }
        foreach (var c in session.AllItems.Where(i => i.Status == ItemStatus.Conflict && i.Action == SyncAction.None))
            session.Write($"CONFLICT left unresolved: {c.RelPath} ({c.Note})");

        if (dryRun)
        {
            foreach (var i in session.AllItems.Where(i => i.Action != SyncAction.None))
                session.Write($"WOULD {i.Action} {i.RelPath}");
            session.Result.Status = RunStatus.Success;
            session.Result.Message = "Dry run — nothing changed.";
            session.Result.EndUtc = DateTime.UtcNow;
            return session.Result;
        }

        session.Execute(ct);
        return Finish(session);
    }

    public static bool RunPre(SyncSession session)
    {
        var s = session.Profile.Scripts;
        if (string.IsNullOrWhiteSpace(s.PreCommand)) return true;
        session.Write("Running pre-command: " + s.PreCommand);
        var (code, output) = Scripts.RunCommand(s.PreCommand, Env(session), s.TimeoutSeconds);
        foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) session.Write("  | " + l.TrimEnd());
        if (code != 0 && s.AbortIfPreCommandFails)
        {
            session.Abort($"Pre-command exited with code {code}.");
            return false;
        }
        return true;
    }

    static Dictionary<string, string> Env(SyncSession s) => new()
    {
        ["DUOSYNC_PROFILE"] = s.Profile.Name,
        ["DUOSYNC_PROFILE_ID"] = s.Profile.Id,
        ["DUOSYNC_TRIGGER"] = s.Result.Trigger,
        ["DUOSYNC_STATUS"] = s.Result.Status.ToString(),
        ["DUOSYNC_COPIED"] = s.Result.Copied.ToString(CultureInfo.InvariantCulture),
        ["DUOSYNC_DELETED"] = s.Result.Deleted.ToString(CultureInfo.InvariantCulture),
        ["DUOSYNC_FAILED"] = s.Result.Failed.ToString(CultureInfo.InvariantCulture),
        ["DUOSYNC_LOG"] = s.Result.LogFile ?? "",
    };

    /// <summary>Post-command, e-mail and history. Also called by the GUI after a manual Execute.</summary>
    public static RunResult Finish(SyncSession session, bool runPost = true)
    {
        var r = session.Result;
        if (r.EndUtc == default) r.EndUtc = DateTime.UtcNow;
        var sc = session.Profile.Scripts;
        if (runPost && !string.IsNullOrWhiteSpace(sc.PostCommand))
        {
            session.Write("Running post-command: " + sc.PostCommand);
            var (code, output) = Scripts.RunCommand(sc.PostCommand, Env(session), sc.TimeoutSeconds);
            foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) session.Write("  | " + l.TrimEnd());
            if (code != 0) session.Write($"Post-command exited with code {code}.");
        }

        var em = session.Profile.Email;
        bool send = em.When switch
        {
            EmailWhen.Always => true,
            EmailWhen.OnErrors => r.Status is not (RunStatus.Success or RunStatus.Cancelled),
            EmailWhen.OnChanges => r.HadChanges || r.Status is not RunStatus.Success,
            _ => false,
        };
        if (send && !string.IsNullOrWhiteSpace(em.SmtpHost) && !string.IsNullOrWhiteSpace(em.To))
        {
            try { Mailer.Send(em, $"DuoSync: {r.ProfileName} — {r.Status}", Report(r), r.LogFile); session.Write("E-mail report sent."); }
            catch (Exception ex) { session.Write("E-mail failed: " + ex.Message); }
        }
        History.Add(r);
        return r;
    }

    public static string Report(RunResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Profile:   {r.ProfileName}");
        sb.AppendLine($"Computer:  {r.Node}");
        sb.AppendLine($"Trigger:   {r.Trigger}");
        sb.AppendLine($"Status:    {r.Status}{(r.Message != null ? " — " + r.Message : "")}");
        sb.AppendLine($"Started:   {r.StartUtc.ToLocalTime():g}   Duration: {TimeSpan.FromSeconds(r.Seconds):hh\\:mm\\:ss}");
        sb.AppendLine($"Scanned:   {r.FilesScannedSource} source / {r.FilesScannedTarget} target files");
        sb.AppendLine($"Copied:    {r.Copied} ({SyncSession.FormatBytes(r.BytesCopied)})   Moved: {r.Moved}   Deleted: {r.Deleted}   Archived: {r.Archived}");
        sb.AppendLine($"Conflicts: {r.ConflictsRenamed} renamed, {r.UnresolvedConflicts} unresolved   Failed: {r.Failed}   Skipped: {r.Skipped}");
        if (r.ErrorSummary.Count > 0)
        {
            sb.AppendLine().AppendLine("Errors by code:");
            foreach (var g in r.ErrorSummary) sb.AppendLine($"  {g.Code}: {g.Count}  e.g. {g.Example}");
        }
        if (r.Errors.Count > 0)
        {
            sb.AppendLine().AppendLine("Errors:");
            foreach (var e in r.Errors.Take(50)) sb.AppendLine("  " + e);
        }
        return sb.ToString();
    }
}
