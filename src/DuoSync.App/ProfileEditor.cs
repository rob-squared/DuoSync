using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DuoSync.Core;
using DuoSync.Core.Exec;
using DuoSync.Core.Models;
using DuoSync.Core.Runner;
using static DuoSync.App.Ui;

namespace DuoSync.App;

/// <summary>Builds the tabbed editor for one profile. Every control writes straight into the profile object.</summary>
public sealed class ProfileEditor
{
    readonly Profile _p;
    readonly Window _owner;
    readonly Action _onNameChanged;

    public ProfileEditor(Profile p, Window owner, Action onNameChanged)
    {
        _p = p; _owner = owner; _onNameChanged = onNameChanged;
    }

    public TabControl Build() => new()
    {
        Items =
        {
            new TabItem { Header = "Folders", Content = FoldersTab() },
            new TabItem { Header = "Compare & filters", Content = CompareTab() },
            new TabItem { Header = "Copying & safety", Content = CopyTab() },
            new TabItem { Header = "Schedule", Content = ScheduleTab() },
            new TabItem { Header = "Scripts & e-mail", Content = ScriptsTab() },
            new TabItem { Header = "History", Content = HistoryTab() },
        },
    };

    static string MethodHelp(SyncMethod m) => m switch
    {
        SyncMethod.Synchronize => "Two-way sync with tracking: new, changed and deleted files on either side are carried to the other. Files changed on both sides are conflicts.",
        SyncMethod.Consolidate => "Two-way, additive: newer and missing files are copied both ways; nothing is ever deleted.",
        SyncMethod.Replicate => "One-way: new and changed source files are copied to the target. Files only in the target are left alone.",
        SyncMethod.Mirror => "One-way mirror backup: the target becomes an exact copy of the source. Files only in the target are removed (archived by default).",
        SyncMethod.Move => "One-way move: files are copied to the target, verified, then removed from the source. Combine with filters to move files by name, size or age.",
        _ => "",
    };

    Control FoldersTab()
    {
        var methodHelp = Hint(MethodHelp(_p.Method));
        var pairsPanel = new StackPanel { Spacing = 8 };
        void RebuildPairs()
        {
            pairsPanel.Children.Clear();
            int n = 1;
            foreach (var pair in _p.Pairs.ToList())
            {
                var pr = pair;
                var remove = new Button { Content = "Remove" };
                remove.Click += (_, _) => { _p.Pairs.Remove(pr); Changed?.Invoke(); RebuildPairs(); };
                var up = new Button { Content = "▲" };
                up.Click += (_, _) => { var i = _p.Pairs.IndexOf(pr); if (i > 0) { _p.Pairs.RemoveAt(i); _p.Pairs.Insert(i - 1, pr); Changed?.Invoke(); RebuildPairs(); } };
                var swap = new Button { Content = "⇅ Swap" };
                swap.Click += (_, _) => { (pr.Source, pr.Target) = (pr.Target, pr.Source); Changed?.Invoke(); RebuildPairs(); };
                var box = new Border
                {
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
                    Child = Stack(
                        HStack(8,
                            Check($"Pair {n++}", pr.Enabled, v => pr.Enabled = v, "Untick to skip this pair without removing it"),
                            new TextBox { Text = pr.Label ?? "", Watermark = "label (optional)", Width = 200 }.Also(t => t.TextChanged += (_, _) => { pr.Label = string.IsNullOrWhiteSpace(t.Text) ? null : t.Text; Changed?.Invoke(); }),
                            up, swap, remove),
                        Row("Source", FolderBox(pr.Source, v => pr.Source = v, _owner)),
                        Row(_p.IsTwoWay ? "Target (other side)" : "Target", FolderBox(pr.Target, v => pr.Target = v, _owner))),
                };
                pairsPanel.Children.Add(box);
            }
        }
        RebuildPairs();

        var add = Btn("+ Add folder pair", () => { _p.Pairs.Add(new FolderPair()); Changed?.Invoke(); RebuildPairs(); });

        return Page(
            Header("Profile"),
            Row("Name", Text(_p.Name, v => { _p.Name = v; _onNameChanged(); })),
            Row("Category", Text(_p.Category, v => { _p.Category = v; _onNameChanged(); }), "Group profiles in the list and in the engine dashboard"),
            Row("Notes", Text(_p.Notes, v => _p.Notes = v, multiline: true)),
            Row("Disabled", Check("Pause this profile's schedule", _p.Paused, v => _p.Paused = v)),

            Header("Method"),
            Row("Sync method", Choice(_p.Method, v => { _p.Method = v; methodHelp.Text = MethodHelp(v); RebuildPairs(); })),
            methodHelp,
            Row("When a file changed on both sides", Choice(_p.ConflictPolicy, v => _p.ConflictPolicy = v, v => v switch
            {
                ConflictPolicy.Ask => "Ask me (left for review in Compare)",
                ConflictPolicy.NewerWins => "Newer file wins",
                ConflictPolicy.SourceWins => "Source wins",
                ConflictPolicy.TargetWins => "Target wins",
                ConflictPolicy.RenameOlder => "Keep both (rename the older one)",
                _ => "Skip",
            })),

            Header("Folder pairs"),
            Hint("Paths can use variables: %USERPROFILE%, {HOME}, {DOCUMENTS}, {DATE:yyyy-MM}, {COMPUTER}, {DRIVE:VolumeLabel} (finds a USB drive by its label wherever it's mounted)."),
            pairsPanel,
            add);
    }

    Control CompareTab()
    {
        var c = _p.Comparison; var f = _p.Filters;
        return Page(
            Header("How files are compared"),
            Row("Compare by", Choice(c.Method, v => c.Method = v, v => v switch
            {
                CompareMethod.SizeAndTimestamp => "Size and timestamp (fast)",
                CompareMethod.Timestamp => "Timestamp only",
                CompareMethod.Size => "Size only",
                CompareMethod.SizeTimestampThenCrc => "Size + timestamp, CRC when only the time differs",
                CompareMethod.Crc32 => "CRC32 of contents (reads everything)",
                _ => "SHA-256 of contents (slowest)",
            })),
            Row("Timestamp tolerance (seconds)", Number(c.TimestampToleranceSeconds, 0, 86400, v => c.TimestampToleranceSeconds = v, 1, "0.##"), "2 s covers FAT/exFAT drives"),
            Check("Ignore exact 1-hour differences (daylight saving on FAT drives)", c.IgnoreDstHourDifference, v => c.IgnoreDstHourDifference = v),
            Check("Also compare attributes (read-only, hidden)", c.CompareAttributes, v => c.CompareAttributes = v),
            Row("Target", Choice(c.TargetScan, v => c.TargetScan = v, v => v == TargetScanMode.Scan ? "Scan the target every run" : "Use the snapshot from the last run (no rescan — for slow links)")),
            Row("Scan threads", Number(c.ScanThreads, 1, 64, v => c.ScanThreads = (int)v)),

            Header("Include / exclude"),
            Hint("One pattern per line. * and ? wildcards, ** for any depth. Patterns with a slash match the relative path (e.g. Photos/**/*.jpg), others match the name. Prefix with re: for a regular expression."),
            Row("Include files (empty = all)", Lines(f.IncludeFiles, "*.docx\n*.xlsx")),
            Row("Exclude files", Lines(f.ExcludeFiles)),
            Row("Include only these folders", Lines(f.IncludeFolders, "Documents/Work")),
            Row("Exclude folders", Lines(f.ExcludeFolders)),
            Row("Minimum size (bytes)", OptionalNumber(f.MinSizeBytes, v => f.MinSizeBytes = v is { } d ? (long)d : null)),
            Row("Maximum size (bytes)", OptionalNumber(f.MaxSizeBytes, v => f.MaxSizeBytes = v is { } d ? (long)d : null)),
            Row("Only modified in the last N days", OptionalNumber(f.ModifiedWithinDays, v => f.ModifiedWithinDays = v)),
            Row("Only older than N days", OptionalNumber(f.ModifiedOlderThanDays, v => f.ModifiedOlderThanDays = v), "With the Move method this archives old files"),
            Check("Skip hidden files and folders", f.SkipHidden, v => f.SkipHidden = v),
            Check("Skip system files", f.SkipSystem, v => f.SkipSystem = v),
            Check("Skip symbolic links / junctions", f.SkipSymlinks, v => f.SkipSymlinks = v),
            Check("Don't create empty folders", f.SkipEmptyFolders, v => f.SkipEmptyFolders = v));
    }

    Control CopyTab()
    {
        var c = _p.Copy; var s = _p.Safety; var a = _p.Archive; var t = _p.Transform;
        var pw = new TextBox { PasswordChar = '•', Watermark = string.IsNullOrEmpty(t.EncryptedPassword) ? "not set" : "(saved — type to change)", Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        pw.TextChanged += (_, _) => { if (!string.IsNullOrEmpty(pw.Text)) { t.EncryptedPassword = SecretProtector.Protect(pw.Text); Changed?.Invoke(); } };
        var restore = Btn("Restore a compressed/encrypted backup…", async () =>
        {
            var src = await _owner.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Backup (target) folder to restore from" });
            var from = src.FirstOrDefault()?.TryGetLocalPath(); if (from == null) return;
            var dst = await _owner.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Restore into" });
            var to = dst.FirstOrDefault()?.TryGetLocalPath(); if (to == null) return;
            var (ok, errors) = await Task.Run(() => DuoSync.Core.Transform.Container.RestoreFolder(from, to, SecretProtector.Unprotect(t.EncryptedPassword)));
            await Info(_owner, "Restore", $"Restored {ok} file(s).{(errors.Count > 0 ? "\n\nErrors:\n" + string.Join("\n", errors.Take(30)) : "")}");
        });

        return Page(
            Header("Copying"),
            Row("Parallel copy threads", Number(c.Threads, 1, 128, v => c.Threads = (int)v), "More threads help on SSDs and network shares"),
            Row("Verify copies", Choice(c.Verify, v => c.Verify = v, v => v switch
            {
                VerifyMode.None => "No verification",
                VerifyMode.SpotCheck => "Spot check (start, middle, end)",
                VerifyMode.Crc32 => "Full CRC32",
                _ => "Full SHA-256",
            })),
            Row("Bandwidth limit (KB/s, 0 = none)", Number(c.BandwidthLimitKBps, 0, 10_000_000, v => c.BandwidthLimitKBps = (int)v, 100)),
            Check("Safe copy (write to a temp file, then swap in — survives network drops)", c.SafeCopy, v => c.SafeCopy = v),
            Check("Keep timestamps", c.PreserveTimestamps, v => c.PreserveTimestamps = v),
            Check("Keep attributes (read-only, hidden)", c.PreserveAttributes, v => c.PreserveAttributes = v),
            Check("Copy permissions (NTFS ACLs / POSIX mode)", c.CopyPermissions, v => c.CopyPermissions = v),
            Check("Re-align permissions on unchanged files (one-way methods)", c.RealignPermissions, v => c.RealignPermissions = v),
            Check("Copy locked/open files via Volume Shadow Copy (Windows, run as administrator)", c.UseShadowCopyForLockedFiles, v => c.UseShadowCopyForLockedFiles = v),
            Check("Run in the background with low CPU and disk priority", c.LowPriority, v => c.LowPriority = v),
            Check("One-way: overwrite a target file even if it is newer", c.OverwriteNewerTarget, v => c.OverwriteNewerTarget = v),
            Check("When contents match but times differ, just fix the timestamp", c.FixTimestampsOnly, v => c.FixTimestampsOnly = v),
            Row("Retries per file", Number(c.Retries, 0, 50, v => c.Retries = (int)v)),
            Row("Seconds between retries", Number(c.RetryDelaySeconds, 0, 3600, v => c.RetryDelaySeconds = (int)v)),

            Header("Safety"),
            Row("Deleted files go to", Choice(s.DeleteMode, v => s.DeleteMode = v, v => v switch
            {
                DeleteMode.Archive => "The version archive (recoverable)",
                DeleteMode.RecycleBin => OperatingSystem.IsMacOS() ? "The Trash" : "The Recycle Bin",
                _ => "Delete permanently",
            })),
            Row("Stop if more than N deletions (0 = no limit)", Number(s.MaxDeletes, 0, 10_000_000, v => s.MaxDeletes = (int)v)),
            Row("Stop if more than this % of target files would be deleted", Number(s.MaxDeletePercent, 0, 100, v => s.MaxDeletePercent = v)),
            Row("Stop if more than N overwrites (0 = no limit)", Number(s.MaxOverwrites, 0, 10_000_000, v => s.MaxOverwrites = (int)v)),
            Check("Stop if a source folder is empty but its target isn't (missing drive)", s.AbortIfSourceEmpty, v => s.AbortIfSourceEmpty = v),

            Header("Version archive"),
            Check("Archive the old version when a file is overwritten", a.ArchiveOnOverwrite, v => a.ArchiveOnOverwrite = v),
            Row("Archive folder", FolderBox(a.Folder ?? "", v => a.Folder = string.IsNullOrWhiteSpace(v) ? null : v, _owner, "empty = .duosync_archive inside each folder")),
            Row("Keep at most N versions per file (0 = all)", Number(a.KeepVersions, 0, 10000, v => a.KeepVersions = (int)v)),
            Row("Delete versions older than N days (0 = never)", Number(a.KeepDays, 0, 36500, v => a.KeepDays = (int)v)),

            Header("Compression & encryption (one-way methods)"),
            Hint("Target files are stored as .dsx containers. Restore them here or with 'duosync-cli restore'."),
            Row("Compression", Choice(t.Compression, v => t.Compression = v)),
            Row("Encrypt with AES-256", Check("", t.Encrypt, v => t.Encrypt = v)),
            Row("Encryption password", pw, "Without the password the backup cannot be read. Keep it somewhere safe."),
            restore);
    }

    Control ScheduleTab()
    {
        var s = _p.Schedule;
        var days = new WrapPanel();
        foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var day = d;
            days.Children.Add(Check(CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day), s.Days.Contains(day),
                v => { if (v && !s.Days.Contains(day)) s.Days.Add(day); else if (!v) s.Days.Remove(day); }).Also(c => c.Margin = new Thickness(0, 0, 12, 0)));
        }
        var hours = Text(FormatHours(s.ExcludedHours), v => { s.ExcludedHours.Clear(); s.ExcludedHours.AddRange(ParseHours(v)); }, "e.g. 9-17  or  8,12,22-23");
        hours.Width = 260; hours.HorizontalAlignment = HorizontalAlignment.Left;
        var chain = Text(string.Join(", ", s.ChainNext), v => { s.ChainNext.Clear(); s.ChainNext.AddRange(v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)); }, "profile names, comma separated");

        return Page(
            Header("When to run"),
            Row("Schedule", Choice(s.Kind, v => s.Kind = v, v => v switch
            {
                ScheduleKind.Manual => "Manually only",
                ScheduleKind.Interval => "Every N minutes",
                ScheduleKind.Daily => "Every day at a time",
                ScheduleKind.Weekly => "On chosen days at a time",
                _ => "Real time (when files change)",
            })),
            Row("Interval (minutes)", Number(s.IntervalMinutes, 1, 525600, v => s.IntervalMinutes = (int)v)),
            Row("Time of day (HH:mm)", Text(s.TimeOfDay, v => s.TimeOfDay = v).Also(t => { t.Width = 120; t.HorizontalAlignment = HorizontalAlignment.Left; })),
            Row("Days", days),
            Row("Never start during these hours", hours),
            Check("Run when the engine starts (computer start-up / login)", s.RunAtStartup, v => s.RunAtStartup = v),
            Check("Run at shutdown / log-off", s.RunAtShutdown, v => s.RunAtShutdown = v),
            Check("Run when the folders become available (USB drive plugged in, share or VPN connected)", s.RunWhenPathAppears, v => s.RunWhenPathAppears = v),

            Header("Real time"),
            Row("Wait for N seconds of quiet first", Number(s.RealTimeDelaySeconds, 1, 86400, v => s.RealTimeDelaySeconds = (int)v)),
            Check("Also watch the target side (two-way methods)", s.WatchTarget, v => s.WatchTarget = v),
            Check("Only rescan the folders that changed (no full rescan)", s.RealTimeNoRescan, v => s.RealTimeNoRescan = v),

            Header("Conditions"),
            Check("Don't run on battery power", s.SkipOnBattery, v => s.SkipOnBattery = v),
            Row("Minimum battery % on battery", Number(s.MinBatteryPercent, 0, 100, v => s.MinBatteryPercent = (int)v)),
            Row("Only when an IP address starts with", Text(s.RequireIpPrefix, v => s.RequireIpPrefix = string.IsNullOrWhiteSpace(v) ? null : v, "e.g. 192.168.1. (home network)")),
            Row("Only when this file/folder exists", Text(s.RequireFileExists, v => s.RequireFileExists = string.IsNullOrWhiteSpace(v) ? null : v)),
            Row("Only when this program is NOT running", Text(s.RequireProcessNotRunning, v => s.RequireProcessNotRunning = string.IsNullOrWhiteSpace(v) ? null : v, "e.g. outlook")),

            Header("Failures, alerts and chains"),
            Row("Retry a failed run after N minutes (0 = no)", Number(s.RetryAfterMinutes, 0, 10080, v => s.RetryAfterMinutes = (int)v)),
            Row("Maximum retries", Number(s.MaxRetries, 0, 100, v => s.MaxRetries = (int)v)),
            Row("Alert if no successful run for N minutes", Number(s.AlertIfNotRunMinutes, 0, 525600, v => s.AlertIfNotRunMinutes = (int)v)),
            Row("Then run these profiles", chain),
            Check("Only continue the chain if this run succeeded", s.ChainOnlyOnSuccess, v => s.ChainOnlyOnSuccess = v));
    }

    static string FormatHours(List<int> hours)
    {
        var parts = new List<string>();
        var h = hours.Distinct().OrderBy(x => x).ToList();
        for (int i = 0; i < h.Count; i++)
        {
            int start = h[i];
            while (i + 1 < h.Count && h[i + 1] == h[i] + 1) i++;
            parts.Add(start == h[i] ? $"{start}" : $"{start}-{h[i]}");
        }
        return string.Join(",", parts);
    }

    static IEnumerable<int> ParseHours(string s)
    {
        foreach (var part in s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var r = part.Split('-');
            if (r.Length == 2 && int.TryParse(r[0], out var a) && int.TryParse(r[1], out var b))
                for (int i = Math.Clamp(a, 0, 23); i <= Math.Clamp(b, 0, 23); i++) yield return i;
            else if (int.TryParse(part, out var x) && x is >= 0 and <= 23) yield return x;
        }
    }

    Control ScriptsTab()
    {
        var sc = _p.Scripts; var e = _p.Email;
        var pw = new TextBox { PasswordChar = '•', Watermark = string.IsNullOrEmpty(e.EncryptedPassword) ? "not set" : "(saved — type to change)", Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        pw.TextChanged += (_, _) => { if (!string.IsNullOrEmpty(pw.Text)) { e.EncryptedPassword = SecretProtector.Protect(pw.Text); Changed?.Invoke(); } };
        var test = Btn("Send a test e-mail", async () =>
        {
            try
            {
                await Task.Run(() => Mailer.Send(e, "DuoSync test", "This is a test message from DuoSync.", null));
                await Info(_owner, "E-mail", "Test message sent.");
            }
            catch (Exception ex) { await Info(_owner, "E-mail failed", ex.Message); }
        });
        return Page(
            Header("Commands"),
            Hint("Run a .bat, .cmd, .ps1, .js, .vbs or .sh file, or any command line. Environment variables DUOSYNC_PROFILE, DUOSYNC_STATUS, DUOSYNC_COPIED, DUOSYNC_DELETED, DUOSYNC_FAILED and DUOSYNC_LOG are set."),
            Row("Before the run", Text(sc.PreCommand, v => sc.PreCommand = string.IsNullOrWhiteSpace(v) ? null : v)),
            Check("Cancel the run if this command fails", sc.AbortIfPreCommandFails, v => sc.AbortIfPreCommandFails = v),
            Row("After the run", Text(sc.PostCommand, v => sc.PostCommand = string.IsNullOrWhiteSpace(v) ? null : v)),
            Row("Timeout (seconds)", Number(sc.TimeoutSeconds, 1, 86400, v => sc.TimeoutSeconds = (int)v)),

            Header("Log"),
            Check("Write a detailed log file for every run", _p.WriteDetailedLog, v => _p.WriteDetailedLog = v),

            Header("E-mail report"),
            Row("Send a report", Choice(e.When, v => e.When = v, v => v switch
            {
                EmailWhen.Never => "Never",
                EmailWhen.Always => "After every run",
                EmailWhen.OnErrors => "Only when something went wrong",
                _ => "When files changed or something went wrong",
            })),
            Row("SMTP server", Text(e.SmtpHost, v => e.SmtpHost = v, "smtp.gmail.com")),
            Row("Port", Number(e.Port, 1, 65535, v => e.Port = (int)v)),
            Check("Use SSL/TLS", e.UseSsl, v => e.UseSsl = v),
            Row("User name", Text(e.User, v => e.User = v)),
            Row("Password", pw, "For Gmail/Outlook use an app password"),
            Row("From", Text(e.From, v => e.From = v)),
            Row("To (comma separated)", Text(e.To, v => e.To = v)),
            Check("Attach the log file", e.AttachLog, v => e.AttachLog = v),
            test);
    }

    Control HistoryTab()
    {
        var runs = History.For(_p.Id);
        var list = new StackPanel { Spacing = 6 };
        if (runs.Count == 0) list.Children.Add(Hint("No runs yet."));
        foreach (var r in runs)
        {
            var run = r;
            var color = r.Status switch
            {
                RunStatus.Success => Colors.SeaGreen, RunStatus.Warnings => Colors.DarkGoldenrod,
                RunStatus.Cancelled or RunStatus.Skipped => Colors.Gray, _ => Colors.IndianRed,
            };
            var openLog = new Button { Content = "Log", IsEnabled = r.LogFile != null && File.Exists(r.LogFile) };
            openLog.Click += (_, _) => DuoSync.Core.Engine.ServiceInstaller.OpenInShell(run.LogFile!);
            var details = new Button { Content = "Details" };
            details.Click += async (_, _) => await Info(_owner, $"{run.ProfileName} — {run.StartUtc.ToLocalTime():g}", ProfileRunner.Report(run));
            list.Children.Add(new Border
            {
                BorderThickness = new Thickness(4, 0, 0, 0), BorderBrush = new SolidColorBrush(color), Padding = new Thickness(10, 4),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        Stack(
                            new TextBlock { Text = $"{r.StartUtc.ToLocalTime():g} · {r.Trigger} · {r.Status}{(r.Message != null ? " — " + r.Message : "")}", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                            Hint($"Copied {r.Copied} ({SyncSession.FormatBytes(r.BytesCopied)}), moved {r.Moved}, deleted {r.Deleted}, archived {r.Archived}, failed {r.Failed}, conflicts {r.ConflictsRenamed + r.UnresolvedConflicts} · {r.Seconds:F1}s"
                                 + (r.ErrorSummary.Count > 0 ? "\nErrors: " + string.Join(", ", r.ErrorSummary.Select(g => $"{g.Code} ×{g.Count}")) : ""))),
                        HStack(6, details, openLog).Also(h => { Grid.SetColumn(h, 1); h.VerticalAlignment = VerticalAlignment.Center; }),
                    },
                },
            });
        }
        return Page(Header("Last runs"), Hint($"The last {History.PerProfile} runs of this profile."), list,
            Btn("Open log folder", () => DuoSync.Core.Engine.ServiceInstaller.OpenInShell(Path.Combine(AppPaths.Logs, string.Concat(_p.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch))))),
            Btn("Reset tracking (next run compares from scratch)", async () =>
            {
                if (await Ask(_owner, "Reset tracking", "Forget what was synced before? The next two-way run will treat every difference as new (newer file wins) and won't propagate deletions once.", "Reset", "Cancel") == "Reset")
                    DuoSync.Core.State.PairState.Reset(_p.Id);
            }));
    }
}
