using System.Collections.Concurrent;
using System.Security.Cryptography;
using Renci.SshNet;

namespace Setplecs.Core.Ssh;

public enum TransferDirection { Upload, Download }
public enum TransferState { Queued, Running, Completed, Skipped, Cancelled, Interrupted, Failed }
public enum ConflictPolicy { Ask, Skip, Rename, Overwrite }

/// <summary>Transfer job with its own identity. A partial file never appears as complete.</summary>
public sealed class TransferJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public Guid BatchId { get; init; }
    public Guid? RetryOf { get; init; }
    public required string SessionLabel { get; init; }
    public Guid? SpaceId { get; init; }
    public Guid? ProfileId { get; init; }
    public required TransferDirection Direction { get; init; }
    public required string SourcePath { get; init; }
    public required string DestinationPath { get; set; }
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Ask;
    public long? TotalBytes { get; internal set; }
    public long BytesDone { get; internal set; }
    public TransferState State { get; internal set; } = TransferState.Queued;
    public string? Reason { get; internal set; }
    public string? Sha256 { get; internal set; }
    public DateTime QueuedUtc { get; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; internal set; }
    public DateTime? FinishedUtc { get; internal set; }
    internal CancellationTokenSource Cts { get; } = new();

    public bool IsActive => State is TransferState.Queued or TransferState.Running;
    public string FileName => Direction == TransferDirection.Upload ? Path.GetFileName(SourcePath) : SourcePath[(SourcePath.LastIndexOf('/') + 1)..];
    public double? Progress => TotalBytes is > 0 ? (double)BytesDone / TotalBytes.Value : null;
}

/// <summary>
/// Transfer queue of an SFTP session. Buttons and dragging go through here.
/// Writes to a temporary file and finishes with a rename. Resuming is not verified in V1:
/// retrying restarts the transfer from scratch, and this is stated.
/// </summary>
public sealed class TransferQueue : IAsyncDisposable
{
    private readonly SftpSession _sftp;
    private readonly ConcurrentQueue<TransferJob> _pending = new();
    private readonly List<TransferJob> _all = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _life = new();
    private readonly Task _worker;

    /// <summary>Conflict resolution when the policy is “Ask”.</summary>
    public Func<TransferJob, Task<ConflictPolicy>>? ResolveConflict { get; set; }

    /// <summary>Change of state or progress (limited to ~10/s per job). Raised from background threads.</summary>
    public event Action<TransferJob>? JobChanged;

    public TransferQueue(SftpSession sftp)
    {
        _sftp = sftp;
        _worker = Task.Run(WorkLoop);
    }

    public IReadOnlyList<TransferJob> Jobs { get { lock (_all) return _all.ToList(); } }
    public bool HasActive { get { lock (_all) return _all.Any(j => j.IsActive); } }

    public TransferJob Enqueue(TransferJob job)
    {
        lock (_all) _all.Add(job);
        _pending.Enqueue(job);
        _signal.Release();
        JobChanged?.Invoke(job);
        return job;
    }

    /// <summary>Queues the upload of a local file or folder. Does not follow local links/junctions.</summary>
    public IReadOnlyList<TransferJob> EnqueueUpload(string localPath, string remoteDir, ConflictPolicy policy, string label)
    {
        var batch = Guid.NewGuid();
        var jobs = new List<TransferJob>();
        void Add(string local, string remote, string? skipReason = null)
        {
            var j = new TransferJob { BatchId = batch, SessionLabel = label, Direction = TransferDirection.Upload, SourcePath = local, DestinationPath = remote, Conflict = policy };
            if (skipReason != null) { j.State = TransferState.Skipped; j.Reason = skipReason; lock (_all) _all.Add(j); JobChanged?.Invoke(j); }
            else Enqueue(j);
            jobs.Add(j);
        }
        void Walk(DirectoryInfo dir, string remote)
        {
            foreach (var e in dir.EnumerateFileSystemInfos())
            {
                var target = SftpSession.Combine(remote, e.Name);
                if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) { Add(e.FullName, target, L.T("Local link or junction not followed.")); continue; }
                if (e is DirectoryInfo d) Walk(d, target);
                else Add(e.FullName, target);
            }
        }
        if (Directory.Exists(localPath))
            Walk(new DirectoryInfo(localPath), SftpSession.Combine(remoteDir, Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar))));
        else
            Add(localPath, SftpSession.Combine(remoteDir, Path.GetFileName(localPath)));
        return jobs;
    }

    /// <summary>Queues the download of a remote file or folder. Does not follow symbolic links when walking folders.</summary>
    public async Task<IReadOnlyList<TransferJob>> EnqueueDownloadAsync(RemoteEntry entry, string localDir, ConflictPolicy policy, string label, CancellationToken ct = default)
    {
        var batch = Guid.NewGuid();
        var jobs = new List<TransferJob>();
        void Add(string remote, string local, string? skipReason = null)
        {
            var j = new TransferJob { BatchId = batch, SessionLabel = label, Direction = TransferDirection.Download, SourcePath = remote, DestinationPath = local, Conflict = policy };
            if (skipReason != null) { j.State = TransferState.Skipped; j.Reason = skipReason; lock (_all) _all.Add(j); JobChanged?.Invoke(j); }
            else Enqueue(j);
            jobs.Add(j);
        }
        async Task Walk(string remoteDir, string local)
        {
            foreach (var e in await _sftp.ListAsync(remoteDir, ct).ConfigureAwait(false))
            {
                var target = Path.Combine(local, SafeLocalName(e.Name));
                switch (e.Kind)
                {
                    case RemoteEntryKind.Directory: await Walk(e.FullPath, target).ConfigureAwait(false); break;
                    case RemoteEntryKind.File: Add(e.FullPath, target); break;
                    case RemoteEntryKind.Symlink: Add(e.FullPath, target, L.T("Symbolic link not followed when walking the folder.")); break;
                    default: Add(e.FullPath, target, L.T("Special file type skipped.")); break;
                }
            }
        }
        if (entry.Kind == RemoteEntryKind.Directory)
            await Walk(entry.FullPath, Path.Combine(localDir, SafeLocalName(entry.Name))).ConfigureAwait(false);
        else
            Add(entry.FullPath, Path.Combine(localDir, SafeLocalName(entry.Name))); // explicit selection: a link is downloaded as its target
        return jobs;
    }

    public void Cancel(Guid jobId)
    {
        TransferJob? j;
        lock (_all) j = _all.FirstOrDefault(x => x.Id == jobId);
        if (j is null || !j.IsActive) return;
        j.Cts.Cancel();
        if (j.State == TransferState.Queued) Finish(j, TransferState.Cancelled, L.T("Canceled before starting."));
    }

    public void CancelAll(string reason)
    {
        foreach (var j in Jobs.Where(j => j.IsActive))
        {
            j.Cts.Cancel();
            if (j.State == TransferState.Queued) Finish(j, TransferState.Cancelled, reason);
        }
    }

    /// <summary>Explicit retry: new job that starts from scratch.</summary>
    public TransferJob? Retry(Guid jobId)
    {
        TransferJob? old;
        lock (_all) old = _all.FirstOrDefault(x => x.Id == jobId);
        if (old is null || old.IsActive || old.State == TransferState.Completed) return null;
        return Enqueue(new TransferJob
        {
            BatchId = old.BatchId, RetryOf = old.Id, SessionLabel = old.SessionLabel, SpaceId = old.SpaceId, ProfileId = old.ProfileId,
            Direction = old.Direction, SourcePath = old.SourcePath, DestinationPath = old.DestinationPath, Conflict = old.Conflict,
        });
    }

    private async Task WorkLoop()
    {
        while (!_life.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(_life.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (!_pending.TryDequeue(out var job)) continue;
            if (job.State != TransferState.Queued) continue;
            await RunJob(job).ConfigureAwait(false);
        }
    }

    private async Task RunJob(TransferJob job)
    {
        job.State = TransferState.Running;
        job.StartedUtc = DateTime.UtcNow;
        JobChanged?.Invoke(job);
        var ct = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, _life.Token).Token;
        try
        {
            if (_sftp.State != Sessions.SessionState.Connected)
                throw new SftpOperationException(SftpFailure.Disconnected, L.T("The files panel is not connected."));
            if (job.Direction == TransferDirection.Upload) await Upload(job, ct).ConfigureAwait(false);
            else await Download(job, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var f = SftpSession.Translate(ex, job.SourcePath);
            var state = f.Failure switch
            {
                SftpFailure.Cancelled => TransferState.Cancelled,
                SftpFailure.Disconnected => TransferState.Interrupted,
                _ => job.Cts.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed,
            };
            if (state == TransferState.Failed && _sftp.State != Sessions.SessionState.Connected) state = TransferState.Interrupted;
            var reason = state == TransferState.Cancelled ? L.T("Canceled by the user.") : f.Message;
            Finish(job, state, reason + (job.Reason is { } extra ? " " + extra : ""));
        }
    }

    private async Task Upload(TransferJob job, CancellationToken ct)
    {
        var info = new FileInfo(job.SourcePath);
        if (!info.Exists) throw new SftpOperationException(SftpFailure.NotFound, L.F($"The local file does not exist: {job.SourcePath}"));
        job.TotalBytes = info.Length;
        var client = _sftp.Client;
        var dir = SftpSession.Parent(job.DestinationPath);
        await EnsureRemoteDir(client, dir, ct).ConfigureAwait(false);

        var exists = await client.ExistsAsync(job.DestinationPath, ct).ConfigureAwait(false);
        if (exists && !await ApplyConflict(job, p => RemoteFreeName(client, p, ct)).ConfigureAwait(false)) return;
        var overwrite = exists && await client.ExistsAsync(job.DestinationPath, ct).ConfigureAwait(false);

        var temp = SftpSession.Combine(dir, $".{Path.GetFileName(job.DestinationPath)}.setplecs-{job.Id.ToString("N")[..8]}.part");
        var finished = false;
        try
        {
            await using (var src = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                var progress = new ThrottledProgress<UploadFileProgressReport>(r => Report(job, (long)r.TotalBytesUploaded));
                await client.UploadFileAsync(src, temp, true, progress, ct).ConfigureAwait(false);
            }
            var remoteSize = (await client.GetAsync(temp, ct).ConfigureAwait(false)).Length;
            if (remoteSize != job.TotalBytes)
                throw new SftpOperationException(SftpFailure.IntegrityMismatch, L.F($"Remote size {remoteSize} differs from local size {job.TotalBytes}."));

            ct.ThrowIfCancellationRequested();
            string? note = null;
            if (overwrite)
            {
                try { client.RenameFile(temp, job.DestinationPath, isPosix: true); }
                catch
                {
                    await client.DeleteFileAsync(job.DestinationPath, ct).ConfigureAwait(false);
                    await client.RenameFileAsync(temp, job.DestinationPath, ct).ConfigureAwait(false);
                    note = L.T("The server does not support atomic replacement: the previous file was deleted before renaming.");
                }
            }
            else
            {
                await client.RenameFileAsync(temp, job.DestinationPath, ct).ConfigureAwait(false);
            }
            finished = true;
            job.Sha256 = await HashFile(job.SourcePath, ct).ConfigureAwait(false);
            job.BytesDone = job.TotalBytes.Value;
            Finish(job, TransferState.Completed, note);
        }
        finally
        {
            if (!finished)
            {
                try
                {
                    if (client.IsConnected && client.Exists(temp)) client.DeleteFile(temp);
                    job.Reason = L.T("Partial remote file deleted.");
                }
                catch { job.Reason = L.F($"Partial remote file kept: {temp}"); }
            }
        }
    }

    private async Task Download(TransferJob job, CancellationToken ct)
    {
        var client = _sftp.Client;
        var remote = await client.GetAsync(job.SourcePath, ct).ConfigureAwait(false);
        if (remote.IsDirectory) throw new SftpOperationException(SftpFailure.Other, L.T("It is a folder: use the folder download."));
        job.TotalBytes = remote.Length;
        Directory.CreateDirectory(Path.GetDirectoryName(job.DestinationPath)!);

        if (File.Exists(job.DestinationPath) && !await ApplyConflict(job, p => Task.FromResult(LocalFreeName(p))).ConfigureAwait(false)) return;

        var temp = job.DestinationPath + $".setplecs-{job.Id.ToString("N")[..8]}.part";
        var finished = false;
        try
        {
            await using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var progress = new ThrottledProgress<DownloadFileProgressReport>(r => Report(job, (long)r.TotalBytesDownloaded));
                await client.DownloadFileAsync(job.SourcePath, dst, progress, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
            }
            var len = new FileInfo(temp).Length;
            if (len != job.TotalBytes)
                throw new SftpOperationException(SftpFailure.IntegrityMismatch, L.F($"{len} bytes received of {job.TotalBytes}: incomplete file."));
            ct.ThrowIfCancellationRequested();
            job.Sha256 = await HashFile(temp, ct).ConfigureAwait(false);
            File.Move(temp, job.DestinationPath, overwrite: true);
            finished = true;
            job.BytesDone = len;
            Finish(job, TransferState.Completed, null);
        }
        finally
        {
            if (!finished)
            {
                try { if (File.Exists(temp)) File.Delete(temp); job.Reason = L.T("Partial local file deleted."); }
                catch { job.Reason = L.F($"Partial local file kept: {temp}"); }
            }
        }
    }

    /// <summary>Returns false if the job is skipped.</summary>
    private async Task<bool> ApplyConflict(TransferJob job, Func<string, Task<string>> freeName)
    {
        var policy = job.Conflict;
        if (policy == ConflictPolicy.Ask)
            policy = ResolveConflict is null ? ConflictPolicy.Skip : await ResolveConflict(job).ConfigureAwait(false);
        switch (policy)
        {
            case ConflictPolicy.Skip:
                Finish(job, TransferState.Skipped, L.T("It already exists at the destination: skipped."));
                return false;
            case ConflictPolicy.Rename:
                job.DestinationPath = await freeName(job.DestinationPath).ConfigureAwait(false);
                return true;
            default:
                return true;
        }
    }

    private static async Task<string> RemoteFreeName(SftpClient c, string path, CancellationToken ct)
    {
        var dir = SftpSession.Parent(path);
        var name = path[(path.LastIndexOf('/') + 1)..];
        for (var i = 1; i < 1000; i++)
        {
            var candidate = SftpSession.Combine(dir, NumberedName(name, i));
            if (!await c.ExistsAsync(candidate, ct).ConfigureAwait(false)) return candidate;
        }
        throw new SftpOperationException(SftpFailure.AlreadyExists, L.T("No free name was found."));
    }

    private static string LocalFreeName(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, NumberedName(name, i));
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new SftpOperationException(SftpFailure.AlreadyExists, L.T("No free name was found."));
    }

    internal static string NumberedName(string name, int i)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? $"{name[..dot]} ({i}){name[dot..]}" : $"{name} ({i})";
    }

    /// <summary>Replaces characters that are invalid on Windows without altering the rest of the name.</summary>
    internal static string SafeLocalName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '|', '?', '*', '\\']).ToHashSet();
        var chars = name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var s = new string(chars).TrimEnd(' ', '.');
        return s.Length == 0 ? "_" : s;
    }

    private static async Task EnsureRemoteDir(SftpClient c, string dir, CancellationToken ct)
    {
        if (dir is "/" or "" || await c.ExistsAsync(dir, ct).ConfigureAwait(false)) return;
        await EnsureRemoteDir(c, SftpSession.Parent(dir), ct).ConfigureAwait(false);
        await c.CreateDirectoryAsync(dir, ct).ConfigureAwait(false);
    }

    public static async Task<string> HashFile(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var h = await SHA256.HashDataAsync(s, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(h);
    }

    private void Report(TransferJob job, long done)
    {
        job.BytesDone = done;
        JobChanged?.Invoke(job);
    }

    private void Finish(TransferJob job, TransferState state, string? reason)
    {
        job.State = state;
        if (reason != null) job.Reason = reason;
        job.FinishedUtc = DateTime.UtcNow;
        JobChanged?.Invoke(job);
    }

    public async ValueTask DisposeAsync()
    {
        CancelAll(L.T("Session closed."));
        _life.Cancel();
        try { await _worker.ConfigureAwait(false); } catch { }
    }

    private sealed class ThrottledProgress<T>(Action<T> report) : IProgress<T>
    {
        private long _last;
        public void Report(T value)
        {
            var now = Environment.TickCount64;
            if (now - _last < 100) return;
            _last = now;
            report(value);
        }
    }
}
