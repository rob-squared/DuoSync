using System.Text.Json.Serialization;

namespace DuoSync.Core.Models;

/// <summary>How the two sides of a folder pair are kept in step.</summary>
public enum SyncMethod
{
    /// <summary>Two-way sync with file tracking: changes, additions and deletions on either side are propagated. Conflicts are detected.</summary>
    Synchronize,
    /// <summary>Two-way "augment both" (consolidation): new/newer files are copied both ways, nothing is ever deleted.</summary>
    Consolidate,
    /// <summary>One-way: new and changed source files are copied to the target. Extra target files are left alone.</summary>
    Replicate,
    /// <summary>One-way mirror backup: the target is made an exact copy of the source (extra target files are deleted).</summary>
    Mirror,
    /// <summary>One-way move: files are copied to the target, verified, then removed from the source.</summary>
    Move,
}

public enum CompareMethod
{
    SizeAndTimestamp,
    Timestamp,
    Size,
    /// <summary>Size + timestamp; when size matches but time differs, contents are hashed (CRC32) to decide.</summary>
    SizeTimestampThenCrc,
    /// <summary>Always compare CRC32 of both files (slow, reads everything).</summary>
    Crc32,
    /// <summary>Always compare SHA-256 of both files (slowest, strongest).</summary>
    Sha256,
}

public enum ConflictPolicy
{
    /// <summary>Leave the conflict unresolved (shown in preview for a manual decision; skipped in unattended runs).</summary>
    Ask,
    NewerWins,
    SourceWins,
    TargetWins,
    /// <summary>Rename the older file (adds "(conflict yyyy-MM-dd HHmmss)") so both versions end up on both sides.</summary>
    RenameOlder,
    Skip,
}

public enum DeleteMode
{
    /// <summary>Move deleted/overwritten files into the version archive.</summary>
    Archive,
    /// <summary>Send to the Recycle Bin (Windows) or Trash (macOS).</summary>
    RecycleBin,
    Permanent,
}

public enum VerifyMode { None, SpotCheck, Crc32, Sha256 }

public enum TargetScanMode
{
    /// <summary>Scan the target folder every run.</summary>
    Scan,
    /// <summary>Trust the snapshot saved after the last run instead of rescanning (for slow network/remote targets).</summary>
    UseSnapshot,
}

public enum CompressionKind { None, GZip, Brotli }

public sealed class FolderPair
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public bool Enabled { get; set; } = true;
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string? Label { get; set; }
}

public sealed class FilterSettings
{
    /// <summary>File patterns to include. Empty = everything. Wildcards (*, ?, **) or "re:" regex. Patterns with a slash match the relative path, otherwise the file name.</summary>
    public List<string> IncludeFiles { get; set; } = new();
    public List<string> ExcludeFiles { get; set; } = new() { "Thumbs.db", "desktop.ini", ".DS_Store", "~$*", "*.dstmp" };
    /// <summary>Folder patterns to exclude (name or relative path).</summary>
    public List<string> ExcludeFolders { get; set; } = new() { "$RECYCLE.BIN", "System Volume Information", ".Trashes", ".Spotlight-V100", ".fseventsd", ".duosync_archive" };
    /// <summary>Folders to include (relative paths); empty = all.</summary>
    public List<string> IncludeFolders { get; set; } = new();
    public long? MinSizeBytes { get; set; }
    public long? MaxSizeBytes { get; set; }
    /// <summary>Only files modified within the last N days.</summary>
    public double? ModifiedWithinDays { get; set; }
    /// <summary>Only files older than N days (handy with the Move method to archive old files).</summary>
    public double? ModifiedOlderThanDays { get; set; }
    public bool SkipHidden { get; set; }
    public bool SkipSystem { get; set; } = true;
    public bool SkipSymlinks { get; set; } = true;
    public bool SkipEmptyFolders { get; set; }
}

public sealed class ComparisonSettings
{
    public CompareMethod Method { get; set; } = CompareMethod.SizeAndTimestamp;
    /// <summary>Timestamps within this many seconds are treated as equal (2 s covers FAT/exFAT drives).</summary>
    public double TimestampToleranceSeconds { get; set; } = 2;
    /// <summary>Treat differences of exactly 1 hour (± tolerance) as equal — daylight-saving shifts on FAT drives.</summary>
    public bool IgnoreDstHourDifference { get; set; } = true;
    /// <summary>Also compare file attributes (read-only, hidden).</summary>
    public bool CompareAttributes { get; set; }
    public TargetScanMode TargetScan { get; set; } = TargetScanMode.Scan;
    /// <summary>Number of threads used to scan folders.</summary>
    public int ScanThreads { get; set; } = 4;
}

public sealed class CopySettings
{
    /// <summary>Parallel copy/delete threads (1-128).</summary>
    public int Threads { get; set; } = 4;
    public VerifyMode Verify { get; set; } = VerifyMode.None;
    /// <summary>Bandwidth limit in KB/s for this profile (0 = unlimited).</summary>
    public int BandwidthLimitKBps { get; set; }
    /// <summary>Write to a temporary file and rename when complete (protects against network interruptions).</summary>
    public bool SafeCopy { get; set; } = true;
    public bool PreserveTimestamps { get; set; } = true;
    public bool PreserveAttributes { get; set; } = true;
    /// <summary>Copy NTFS ACLs (Windows) / POSIX permissions (macOS).</summary>
    public bool CopyPermissions { get; set; }
    /// <summary>Re-apply permissions to files that are otherwise identical.</summary>
    public bool RealignPermissions { get; set; }
    /// <summary>Windows: use a Volume Shadow Copy to read locked files (needs administrator rights).</summary>
    public bool UseShadowCopyForLockedFiles { get; set; }
    public int Retries { get; set; } = 2;
    public int RetryDelaySeconds { get; set; } = 5;
    /// <summary>Lower process/IO priority while running so it stays in the background.</summary>
    public bool LowPriority { get; set; }
    /// <summary>One-way methods: overwrite a target file even if it is newer than the source.</summary>
    public bool OverwriteNewerTarget { get; set; }
    /// <summary>Copy files whose size/time differ but contents are identical just to update timestamps (otherwise only the timestamp is fixed).</summary>
    public bool FixTimestampsOnly { get; set; } = true;
}

public sealed class SafetySettings
{
    /// <summary>Abort if more than this many deletions would happen (0 = no limit).</summary>
    public int MaxDeletes { get; set; }
    /// <summary>Abort if more than this percent of target files would be deleted (0 = no limit).</summary>
    public double MaxDeletePercent { get; set; } = 50;
    /// <summary>Abort if more than this many existing files would be overwritten (0 = no limit).</summary>
    public int MaxOverwrites { get; set; }
    /// <summary>Abort if a source root is empty but its target is not (protects against a missing/unmounted drive).</summary>
    public bool AbortIfSourceEmpty { get; set; } = true;
    public DeleteMode DeleteMode { get; set; } = DeleteMode.Archive;
}

public sealed class ArchiveSettings
{
    public bool ArchiveOnOverwrite { get; set; } = true;
    /// <summary>Custom archive folder. Empty = ".duosync_archive" inside each side's root.</summary>
    public string? Folder { get; set; }
    /// <summary>Keep at most N old versions of each file (0 = unlimited).</summary>
    public int KeepVersions { get; set; } = 10;
    /// <summary>Delete archived versions older than N days (0 = keep forever).</summary>
    public int KeepDays { get; set; } = 90;
}

public sealed class TransformSettings
{
    /// <summary>Store target files compressed (one-way methods only).</summary>
    public CompressionKind Compression { get; set; } = CompressionKind.None;
    /// <summary>Encrypt target files with AES-256 (one-way methods only).</summary>
    public bool Encrypt { get; set; }
    /// <summary>Password for encryption. Stored protected (DPAPI on Windows, obfuscated elsewhere) — see SecretProtector.</summary>
    public string? EncryptedPassword { get; set; }
    [JsonIgnore] public bool Active => Compression != CompressionKind.None || Encrypt;
}

public sealed class ScriptSettings
{
    /// <summary>Command run before the profile (bat, cmd, ps1, js, vbs, sh, or any command line).</summary>
    public string? PreCommand { get; set; }
    public string? PostCommand { get; set; }
    public bool AbortIfPreCommandFails { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 600;
}

public enum EmailWhen { Never, Always, OnErrors, OnChanges }

public sealed class EmailSettings
{
    public EmailWhen When { get; set; } = EmailWhen.Never;
    public string SmtpHost { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string? User { get; set; }
    public string? EncryptedPassword { get; set; }
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public bool AttachLog { get; set; } = true;
}

public enum ScheduleKind { Manual, Interval, Daily, Weekly, RealTime }

public sealed class ScheduleSettings
{
    public ScheduleKind Kind { get; set; } = ScheduleKind.Manual;
    public int IntervalMinutes { get; set; } = 60;
    /// <summary>Local time of day for Daily/Weekly, "HH:mm".</summary>
    public string TimeOfDay { get; set; } = "02:00";
    public List<DayOfWeek> Days { get; set; } = Enum.GetValues<DayOfWeek>().ToList();
    /// <summary>Hours of the day (0-23) during which scheduled runs must not start.</summary>
    public List<int> ExcludedHours { get; set; } = new();
    public bool RunAtStartup { get; set; }
    public bool RunAtShutdown { get; set; }
    /// <summary>Run when one of the profile's roots (e.g. a USB drive or network share) becomes available.</summary>
    public bool RunWhenPathAppears { get; set; }
    /// <summary>Real-time: seconds of quiet after the last change before running.</summary>
    public int RealTimeDelaySeconds { get; set; } = 10;
    /// <summary>Real-time: also watch the target side (two-way methods).</summary>
    public bool WatchTarget { get; set; } = true;
    /// <summary>Real-time: only rescan the changed folders instead of everything.</summary>
    public bool RealTimeNoRescan { get; set; } = true;
    public bool SkipOnBattery { get; set; }
    public int MinBatteryPercent { get; set; }
    /// <summary>Only run if one of this computer's IP addresses starts with this prefix.</summary>
    public string? RequireIpPrefix { get; set; }
    public string? RequireFileExists { get; set; }
    public string? RequireProcessNotRunning { get; set; }
    public int RetryAfterMinutes { get; set; }
    public int MaxRetries { get; set; } = 3;
    /// <summary>Report an error if the profile has not completed successfully for this many minutes (0 = off).</summary>
    public int AlertIfNotRunMinutes { get; set; }
    /// <summary>Profile ids/names to run after this one finishes (profile chain).</summary>
    public List<string> ChainNext { get; set; } = new();
    public bool ChainOnlyOnSuccess { get; set; } = true;
}

public sealed class Profile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "New profile";
    public string Category { get; set; } = "General";
    public string? Notes { get; set; }
    public bool Paused { get; set; }
    public SyncMethod Method { get; set; } = SyncMethod.Synchronize;
    public ConflictPolicy ConflictPolicy { get; set; } = ConflictPolicy.NewerWins;
    public List<FolderPair> Pairs { get; set; } = new();
    public FilterSettings Filters { get; set; } = new();
    public ComparisonSettings Comparison { get; set; } = new();
    public CopySettings Copy { get; set; } = new();
    public SafetySettings Safety { get; set; } = new();
    public ArchiveSettings Archive { get; set; } = new();
    public TransformSettings Transform { get; set; } = new();
    public ScriptSettings Scripts { get; set; } = new();
    public EmailSettings Email { get; set; } = new();
    public ScheduleSettings Schedule { get; set; } = new();
    public bool WriteDetailedLog { get; set; } = true;

    [JsonIgnore] public bool IsTwoWay => Method is SyncMethod.Synchronize or SyncMethod.Consolidate;

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) yield return "Profile needs a name.";
        if (!Pairs.Any(p => p.Enabled)) yield return "Add at least one enabled folder pair.";
        foreach (var p in Pairs.Where(p => p.Enabled))
        {
            if (string.IsNullOrWhiteSpace(p.Source) || string.IsNullOrWhiteSpace(p.Target))
                yield return $"Folder pair {p.Label ?? p.Id} needs both a source and a target.";
            else if (string.Equals(p.Source.TrimEnd('/', '\\'), p.Target.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                yield return $"Folder pair {p.Label ?? p.Id}: source and target are the same folder.";
        }
        if (Transform.Active && IsTwoWay)
            yield return "Compression/encryption can only be used with one-way methods (Replicate, Mirror, Move).";
        if (Transform.Encrypt && string.IsNullOrEmpty(Transform.EncryptedPassword))
            yield return "Encryption is on but no password is set.";
        if (Copy.Threads is < 1 or > 128) yield return "Copy threads must be between 1 and 128.";
    }

    public Profile Clone() => Json.Clone(this);
}
