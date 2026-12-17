using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using DuoSync.Core.Compare;
using DuoSync.Core.Models;
using DuoSync.Core.Scanning;
using DuoSync.Core.Transform;

namespace DuoSync.Core.Exec;

public sealed class FileProgress
{
    public required string Path { get; init; }
    public long Done;
    public long Total { get; init; }
    public double Percent => Total <= 0 ? 100 : Math.Min(100, Done * 100.0 / Total);
}

public sealed class RunProgress
{
    public volatile string Phase = "Idle";
    public long FilesTotal, FilesDone, BytesTotal, BytesDone, Errors;
    public ConcurrentDictionary<string, FileProgress> Active { get; } = new();
    public double Percent => BytesTotal > 0 ? Math.Min(100, BytesDone * 100.0 / BytesTotal)
                           : FilesTotal > 0 ? FilesDone * 100.0 / FilesTotal : 0;
}

/// <summary>Pause/resume gate shared by all worker threads.</summary>
public sealed class PauseGate
{
    readonly ManualResetEventSlim _ev = new(true);
    public bool IsPaused => !_ev.IsSet;
    public void Pause() => _ev.Reset();
    public void Resume() => _ev.Set();
    public void Wait(CancellationToken ct) { if (!_ev.IsSet) _ev.Wait(ct); }
}

public sealed class ExecStats
{
    public int Copied, Deleted, Archived, Moved, TimestampsFixed, Renamed, Failed, Skipped, FoldersCreated, FoldersDeleted;
    public long BytesCopied;
}

public sealed class VerifyException(string m) : IOException(m);

public sealed class Executor
{
    readonly Profile _p;
    readonly PairPlan _plan;
    readonly string? _password;
    readonly Action<string> _log;
    readonly RunProgress _progress;
    readonly PauseGate _pause;
    readonly Throttle _throttle;
    readonly ShadowCopies? _shadow;
    readonly Archiver _archiver;
    public ExecStats Stats { get; } = new();

    public Executor(Profile p, PairPlan plan, string? password, Action<string> log, RunProgress progress, PauseGate pause, Throttle throttle, ShadowCopies? shadow)
    {
        _p = p; _plan = plan; _password = password; _log = log; _progress = progress; _pause = pause; _throttle = throttle; _shadow = shadow;
        _archiver = new Archiver(p.Archive, plan.Pair.Id);
    }

    string SrcAbs(string rel) => Scanner.Combine(_plan.SourceRoot, rel);
    string TgtAbs(string rel) => Scanner.Combine(_plan.TargetRoot, rel);
    bool Transformed => _p.Transform.Active;

    public void Run(IEnumerable<SyncItem> items, CancellationToken ct)
    {
        var work = items.Where(i => i.Action != SyncAction.None && i.Outcome == ItemOutcome.Pending).ToList();
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(_p.Copy.Threads, 1, 128), CancellationToken = ct };
        bool low = _p.Copy.LowPriority;

        // 1. create folders (parents first)
        foreach (var it in work.Where(i => i.IsDir && i.Action is SyncAction.CopyToTarget or SyncAction.CopyToSource).OrderBy(i => i.RelPath.Length))
            Do(it, ct);
        // 2. file copies / moves / fixes
        Parallel.ForEach(work.Where(i => !i.IsDir && !i.IsDelete), po, it => { Priority.Begin(low); try { Do(it, ct); } finally { Priority.End(low); } });
        // 3. file deletions
        Parallel.ForEach(work.Where(i => !i.IsDir && i.IsDelete), po, it => { Priority.Begin(low); try { Do(it, ct); } finally { Priority.End(low); } });
        // 4. folder deletions, deepest first
        foreach (var it in work.Where(i => i.IsDir && i.IsDelete).OrderByDescending(i => i.RelPath.Count(c => c == '/')))
            Do(it, ct);
        // 5. folder permissions / leftovers
        foreach (var it in work.Where(i => i.IsDir && i.Action == SyncAction.RealignPermissions)) Do(it, ct);

        try { var n = _archiver.Purge(); if (n > 0) _log($"Archive cleanup removed {n} old version(s)."); }
        catch (Exception ex) { _log("Archive cleanup failed: " + ex.Message); }
    }

    void Do(SyncItem it, CancellationToken ct)
    {
        if (it.Outcome != ItemOutcome.Pending || it.Action == SyncAction.None) return;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            _pause.Wait(ct);
            try
            {
                Execute(it, ct);
                it.Outcome = ItemOutcome.Done;
                it.Error = null;
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (SkipException sx)
            {
                it.Outcome = ItemOutcome.Skipped; it.Error = sx.Message;
                Interlocked.Increment(ref Stats.Skipped);
                _log($"SKIP  {it.RelPath}: {sx.Message}");
                break;
            }
            catch (Exception ex) when (attempt < _p.Copy.Retries && ex is IOException or UnauthorizedAccessException)
            {
                _log($"RETRY {it.RelPath}: {ex.Message}");
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(0, _p.Copy.RetryDelaySeconds)));
            }
            catch (Exception ex)
            {
                it.Outcome = ItemOutcome.Failed;
                it.Error = ex.Message;
                it.ErrorCode = ex.HResult;
                Interlocked.Increment(ref Stats.Failed);
                Interlocked.Increment(ref _progress.Errors);
                _log($"ERROR {it.Action} {it.RelPath}: {ex.Message}");
                break;
            }
        }
        Interlocked.Increment(ref _progress.FilesDone);
    }

    sealed class SkipException(string m) : Exception(m);

    void Execute(SyncItem it, CancellationToken ct)
    {
        var rel = it.RelPath;
        switch (it.Action)
        {
            case SyncAction.CopyToTarget when it.IsDir:
                Directory.CreateDirectory(TgtAbs(rel));
                if (_p.Copy.CopyPermissions) TryPerm(SrcAbs(rel), TgtAbs(rel), true);
                Interlocked.Increment(ref Stats.FoldersCreated);
                _log($"MKDIR → {rel}");
                return;
            case SyncAction.CopyToSource when it.IsDir:
                Directory.CreateDirectory(SrcAbs(rel));
                if (_p.Copy.CopyPermissions) TryPerm(TgtAbs(rel), SrcAbs(rel), true);
                Interlocked.Increment(ref Stats.FoldersCreated);
                _log($"MKDIR ← {rel}");
                return;
            case SyncAction.DeleteTarget when it.IsDir:
                DeleteDir(TgtAbs(rel), rel); return;
            case SyncAction.DeleteSource when it.IsDir:
                DeleteDir(SrcAbs(rel), rel); return;

            case SyncAction.CopyToTarget:
                CopyFile(_plan.SourceRoot, rel, it.Source!, _plan.TargetRoot, it.Target, "target", Transformed, ct);
                _log($"COPY  → {rel}");
                return;
            case SyncAction.CopyToSource:
                CopyFile(_plan.TargetRoot, rel, it.Target!, _plan.SourceRoot, it.Source, "source", false, ct);
                _log($"COPY  ← {rel}");
                return;
            case SyncAction.MoveToTarget:
                CopyFile(_plan.SourceRoot, rel, it.Source!, _plan.TargetRoot, it.Target, "target", Transformed, ct);
                var sp = SrcAbs(rel);
                var fi = new FileInfo(sp);
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                File.Delete(sp);
                Interlocked.Increment(ref Stats.Moved);
                _log($"MOVE  → {rel}");
                return;
            case SyncAction.DeleteTarget:
                DeleteFile(_plan.TargetRoot, "target", rel, it.Target?.StoredRelPath ?? rel);
                _log($"DEL   target {rel}");
                return;
            case SyncAction.DeleteSource:
                DeleteFile(_plan.SourceRoot, "source", rel, rel);
                _log($"DEL   source {rel}");
                return;
            case SyncAction.FixTimestampOnTarget:
                File.SetLastWriteTimeUtc(TgtAbs(it.Target!.StoredRelPath ?? rel), it.Source!.MTimeUtc);
                Interlocked.Increment(ref Stats.TimestampsFixed);
                _log($"TIME  → {rel}");
                return;
            case SyncAction.FixTimestampOnSource:
                File.SetLastWriteTimeUtc(SrcAbs(rel), it.Target!.MTimeUtc);
                Interlocked.Increment(ref Stats.TimestampsFixed);
                _log($"TIME  ← {rel}");
                return;
            case SyncAction.RealignPermissions:
                TryPerm(SrcAbs(rel), TgtAbs(it.Target?.StoredRelPath ?? rel), it.IsDir, throwOnError: true);
                return;
            case SyncAction.RenameOlder:
                RenameOlder(it, ct);
                return;
        }
    }

    void TryPerm(string from, string to, bool isDir, bool throwOnError = false)
    {
        try { Permissions.Copy(from, to, isDir); }
        catch (Exception ex) { if (throwOnError) throw; _log($"WARN  permissions {to}: {ex.Message}"); }
    }

    void RenameOlder(SyncItem it, CancellationToken ct)
    {
        var s = it.Source!; var t = it.Target!;
        bool sourceOlder = s.MTimeUtc <= t.MTimeUtc;
        var older = sourceOlder ? s : t;
        var olderRoot = sourceOlder ? _plan.SourceRoot : _plan.TargetRoot;
        var newerRoot = sourceOlder ? _plan.TargetRoot : _plan.SourceRoot;
        var newer = sourceOlder ? t : s;

        var dir = it.RelPath.Contains('/') ? it.RelPath[..it.RelPath.LastIndexOf('/')] + "/" : "";
        var name = it.RelPath[dir.Length..];
        var stamp = older.MTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
        var conflictRel = $"{dir}{Path.GetFileNameWithoutExtension(name)} (conflict {stamp}){Path.GetExtension(name)}";
        int n = 2;
        while (File.Exists(Scanner.Combine(olderRoot, conflictRel)) || File.Exists(Scanner.Combine(newerRoot, conflictRel)))
            conflictRel = $"{dir}{Path.GetFileNameWithoutExtension(name)} (conflict {stamp} {n++}){Path.GetExtension(name)}";

        File.Move(Scanner.Combine(olderRoot, it.RelPath), Scanner.Combine(olderRoot, conflictRel));
        // newer version → older side
        CopyFile(newerRoot, it.RelPath, newer, olderRoot, null, sourceOlder ? "source" : "target", false, ct);
        // renamed older version → newer side
        var renamed = new FileEntry { RelPath = conflictRel, Size = older.Size, MTimeUtc = older.MTimeUtc, Attributes = older.Attributes };
        CopyFile(olderRoot, conflictRel, renamed, newerRoot, null, sourceOlder ? "target" : "source", false, ct);
        Interlocked.Increment(ref Stats.Renamed);
        _log($"CONFLICT {it.RelPath}: older copy kept as {conflictRel}");
    }

    void DeleteDir(string abs, string rel)
    {
        if (!Directory.Exists(abs)) return;
        if (Directory.EnumerateFileSystemEntries(abs).Any())
            throw new SkipException("folder is not empty (contains excluded or new files)");
        if (_p.Safety.DeleteMode == DeleteMode.RecycleBin) Trash.Send(abs);
        else Directory.Delete(abs);
        Interlocked.Increment(ref Stats.FoldersDeleted);
        _log($"RMDIR {rel}");
    }

    void DeleteFile(string root, string side, string rel, string storedRel)
    {
        var abs = Scanner.Combine(root, storedRel);
        if (!File.Exists(abs)) return;
        switch (_p.Safety.DeleteMode)
        {
            case DeleteMode.Archive:
                _archiver.Archive(root, side, storedRel, abs);
                Interlocked.Increment(ref Stats.Archived);
                break;
            case DeleteMode.RecycleBin:
                Trash.Send(abs);
                break;
            default:
                var fi = new FileInfo(abs);
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                File.Delete(abs);
                break;
        }
        Interlocked.Increment(ref Stats.Deleted);
    }

    Stream OpenSource(string abs)
    {
        try { return Hasher.OpenShared(abs, 1 << 20); }
        catch (IOException) when (_shadow != null && OperatingSystem.IsWindows())
        {
            var mapped = _shadow.MapPath(abs) ?? throw new IOException($"File is locked and no shadow copy is available: {abs}");
            _log($"Reading locked file from shadow copy: {abs}");
            return new FileStream(mapped, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
        }
    }

    void CopyFile(string fromRoot, string rel, FileEntry from, string toRoot, FileEntry? existing, string toSide, bool toContainer, CancellationToken ct)
    {
        var srcAbs = Scanner.Combine(fromRoot, rel);
        var dstRel = toContainer ? rel + Container.Extension : rel;
        var dstAbs = Scanner.Combine(toRoot, dstRel);
        var existingAbs = existing != null ? Scanner.Combine(toRoot, existing.StoredRelPath ?? rel) : (File.Exists(dstAbs) ? dstAbs : null);
        Directory.CreateDirectory(Path.GetDirectoryName(dstAbs)!);

        bool safe = _p.Copy.SafeCopy;
        if (!safe && existingAbs != null && File.Exists(existingAbs)) PrepareOverwrite(toRoot, toSide, existing?.StoredRelPath ?? rel, existingAbs);
        var tmp = safe ? dstAbs + ".dstmp" : dstAbs;

        var verify = _p.Copy.Verify;
        if (toContainer && verify == VerifyMode.SpotCheck) verify = VerifyMode.Crc32;
        HashKind? fullKind = verify switch { VerifyMode.Crc32 => HashKind.Crc32, VerifyMode.Sha256 => HashKind.Sha256, _ => null };

        var fp = new FileProgress { Path = rel, Total = from.Size };
        _progress.Active[rel + "|" + toSide] = fp;
        string? readHash = null;
        try
        {
            using (var input = OpenSource(srcAbs))
            using (var ps = new ProgressStream(input, this, fp, fullKind, ct))
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                if (toContainer) Container.Encode(ps, output, from.Size, _p.Transform, _password, ct);
                else
                {
                    var buf = new byte[1 << 20]; int n;
                    while ((n = ps.Read(buf, 0, buf.Length)) > 0) output.Write(buf, 0, n);
                }
                output.Flush(true);
                readHash = ps.HashValue;
            }

            if (_p.Copy.PreserveTimestamps)
            {
                File.SetLastWriteTimeUtc(tmp, from.MTimeUtc);
                if (OperatingSystem.IsWindows()) try { File.SetCreationTimeUtc(tmp, File.GetCreationTimeUtc(srcAbs)); } catch { }
            }

            if (verify != VerifyMode.None) Verify(srcAbs, tmp, toContainer, verify, readHash, ct);

            if (safe)
            {
                if (existingAbs != null && File.Exists(existingAbs)) PrepareOverwrite(toRoot, toSide, existing?.StoredRelPath ?? rel, existingAbs);
                File.Move(tmp, dstAbs, true);
            }
        }
        catch
        {
            if (safe) try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        finally { _progress.Active.TryRemove(rel + "|" + toSide, out _); }

        if (_p.Copy.PreserveAttributes)
        {
            try
            {
                var keep = from.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive);
                if (OperatingSystem.IsWindows()) File.SetAttributes(dstAbs, keep == 0 ? FileAttributes.Normal : keep);
                else if (keep.HasFlag(FileAttributes.ReadOnly)) new FileInfo(dstAbs).IsReadOnly = true;
            }
            catch (Exception ex) { _log($"WARN  attributes {rel}: {ex.Message}"); }
        }
        if (_p.Copy.CopyPermissions) TryPerm(srcAbs, dstAbs, false);

        Interlocked.Increment(ref Stats.Copied);
        Interlocked.Add(ref Stats.BytesCopied, from.Size);
    }

    void PrepareOverwrite(string root, string side, string storedRel, string abs)
    {
        if (_p.Archive.ArchiveOnOverwrite) { _archiver.Archive(root, side, storedRel, abs); Interlocked.Increment(ref Stats.Archived); }
        else { var fi = new FileInfo(abs); if (fi.IsReadOnly) fi.IsReadOnly = false; }
    }

    void Verify(string srcAbs, string written, bool container, VerifyMode mode, string? readHash, CancellationToken ct)
    {
        if (mode == VerifyMode.SpotCheck)
        {
            if (Hasher.Hash(srcAbs, HashKind.Spot, ct) != Hasher.Hash(written, HashKind.Spot, ct))
                throw new VerifyException("Verification failed (spot check mismatch)");
            return;
        }
        var kind = mode == VerifyMode.Crc32 ? HashKind.Crc32 : HashKind.Sha256;
        string writtenHash;
        if (container)
        {
            using var sink = new HashSink(kind);
            Container.Decode(written, sink, _password, ct);
            writtenHash = sink.Value;
        }
        else writtenHash = Hasher.Hash(written, kind, ct);
        if (!string.Equals(readHash, writtenHash, StringComparison.OrdinalIgnoreCase))
            throw new VerifyException($"Verification failed ({kind} mismatch)");
    }

    internal void Count(FileProgress fp, int n, CancellationToken ct)
    {
        _pause.Wait(ct);
        _throttle.Consume(n, ct);
        Interlocked.Add(ref fp.Done, n);
        Interlocked.Add(ref _progress.BytesDone, n);
    }

    sealed class ProgressStream(Stream inner, Executor ex, FileProgress fp, HashKind? kind, CancellationToken ct) : Stream
    {
        readonly Crc32? _crc = kind == HashKind.Crc32 ? new Crc32() : null;
        readonly IncrementalHash? _sha = kind == HashKind.Sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        public string? HashValue => _crc != null ? _crc.Value.ToString("X8") : _sha != null ? Convert.ToHexString(_sha.GetHashAndReset()) : null;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            int n = inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _crc?.Append(buffer.AsSpan(offset, n));
                _sha?.AppendData(buffer, offset, n);
                ex.Count(fp, n, ct);
            }
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { _sha?.Dispose(); base.Dispose(disposing); }
    }

    sealed class HashSink(HashKind kind) : Stream
    {
        readonly Crc32? _crc = kind == HashKind.Crc32 ? new Crc32() : null;
        readonly IncrementalHash? _sha = kind == HashKind.Sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        public string Value => _crc != null ? _crc.Value.ToString("X8") : Convert.ToHexString(_sha!.GetHashAndReset());
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { _crc?.Append(buffer.AsSpan(offset, count)); _sha?.AppendData(buffer, offset, count); }
        protected override void Dispose(bool disposing) { _sha?.Dispose(); base.Dispose(disposing); }
    }
}
