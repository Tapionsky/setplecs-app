using System.Security.Cryptography;
using System.Text;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

[Trait("Category", "Lab")]
public sealed class SftpLabTests
{
    private static async Task<(SftpSession Sftp, TransferQueue Queue)> Open(TestEnv env, int port = Lab.FullPort)
    {
        env.Ui.Secrets.Enqueue(Lab.Password);
        var sftp = new SftpSession(env.Connector, env.Target(port: port));
        await sftp.ConnectAsync(TestContext.Current.CancellationToken);
        return (sftp, new TransferQueue(sftp));
    }

    private static async Task<TransferJob> WaitDone(TransferJob j, int timeoutMs = 30000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (j.IsActive && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(50);
        Assert.False(j.IsActive, "The transfer did not finish in time.");
        return j;
    }

    private static Dictionary<string, string> ParseSums(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split("  ", 2))
            .ToDictionary(p => p[1].Trim(), p => p[0]);

    [Fact]
    public async Task List_ShowsHiddenSymlinksAndMetadata()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var (sftp, q) = await Open(env);
        await using var _ = q; await using var __ = sftp;
        Assert.Equal(SessionState.Connected, sftp.State);
        Assert.Equal("/home/setplecs", sftp.HomeDirectory);

        var list = await sftp.ListAsync("/home/setplecs/data");
        Assert.Contains(list, e => e.Name == ".hidden" && e.Hidden);
        Assert.Contains(list, e => e.Name == "loop" && e.Kind == RemoteEntryKind.Symlink);
        var inv = Assert.Single(list, e => e.Name == "inventory.csv");
        Assert.Equal(RemoteEntryKind.File, inv.Kind);
        Assert.NotNull(inv.Size);
        Assert.StartsWith("-rw", inv.Permissions);
        Assert.NotNull(inv.ModifiedUtc);
        Assert.Equal(RemoteEntryKind.Directory, list[0].Kind); // folders first
    }

    [Fact]
    public async Task DownloadKnownFiles_MatchServerHashes()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var (sftp, q) = await Open(env);
        await using var _ = q; await using var __ = sftp;

        var sumsJob = q.Enqueue(new TransferJob { SessionLabel = "lab", Direction = TransferDirection.Download,
            SourcePath = "/home/setplecs/data/SHA256SUMS", DestinationPath = Path.Combine(env.Dir, "SHA256SUMS") });
        await WaitDone(sumsJob);
        var sums = ParseSums(await File.ReadAllTextAsync(sumsJob.DestinationPath));

        foreach (var name in new[] { "inventory.csv", "test report ñ €.txt", "large-25MB.bin" })
        {
            var entry = (await sftp.ListAsync("/home/setplecs/data")).Single(e => e.Name == name);
            var jobs = await q.EnqueueDownloadAsync(entry, env.Dir, ConflictPolicy.Overwrite, "lab");
            var j = await WaitDone(Assert.Single(jobs));
            Assert.Equal(TransferState.Completed, j.State);
            Assert.Equal(sums[name], j.Sha256);
            Assert.Equal(sums[name], await TransferQueue.HashFile(j.DestinationPath, default));
            Assert.Equal(j.TotalBytes, new FileInfo(j.DestinationPath).Length);
        }
        Assert.Empty(Directory.GetFiles(env.Dir, "*.part"));
    }

    [Fact]
    public async Task UploadUnicodeName_RoundTrip_AndConflictPolicies()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var (sftp, q) = await Open(env);
        await using var _ = q; await using var __ = sftp;
        var remoteDir = $"/home/setplecs/subidas-{Guid.NewGuid():N}";
        var local = Path.Combine(env.Dir, "Technical report ñ € 01.txt");
        await File.WriteAllTextAsync(local, "version 1 · ñandú €\n", Encoding.UTF8);

        var up = await WaitDone(Assert.Single(q.EnqueueUpload(local, remoteDir, ConflictPolicy.Ask, "lab")));
        Assert.Equal(TransferState.Completed, up.State);
        Assert.Equal($"{remoteDir}/Technical report ñ € 01.txt", up.DestinationPath);

        // Conflict: skipping keeps the remote file.
        await File.WriteAllTextAsync(local, "version 2\n");
        var skip = await WaitDone(Assert.Single(q.EnqueueUpload(local, remoteDir, ConflictPolicy.Skip, "lab")));
        Assert.Equal(TransferState.Skipped, skip.State);

        // Renaming creates “(1)”.
        var ren = await WaitDone(Assert.Single(q.EnqueueUpload(local, remoteDir, ConflictPolicy.Rename, "lab")));
        Assert.Equal(TransferState.Completed, ren.State);
        Assert.EndsWith("Technical report ñ € 01 (1).txt", ren.DestinationPath);

        // Overwriting replaces it (posix-rename in OpenSSH).
        var ow = await WaitDone(Assert.Single(q.EnqueueUpload(local, remoteDir, ConflictPolicy.Overwrite, "lab")));
        Assert.Equal(TransferState.Completed, ow.State);
        Assert.Null(ow.Reason); // atomic replacement available

        // Download to check the hash.
        var downDir = Path.Combine(env.Dir, "bajada");
        var entry = (await sftp.ListAsync(remoteDir)).Single(e => e.Name == "Technical report ñ € 01.txt");
        var down = await WaitDone(Assert.Single(await q.EnqueueDownloadAsync(entry, downDir, ConflictPolicy.Ask, "lab")));
        Assert.Equal(TransferState.Completed, down.State);
        Assert.Equal(await TransferQueue.HashFile(local, default), down.Sha256);
        Assert.Equal("version 2\n", await File.ReadAllTextAsync(down.DestinationPath));

        // No temporary leftovers on the server.
        Assert.DoesNotContain(await sftp.ListAsync(remoteDir), e => e.Name.EndsWith(".part"));
        await sftp.DeleteAsync((await sftp.StatAsync(remoteDir))!);
        Assert.Null(await sftp.StatAsync(remoteDir));
    }

    [Fact]
    public async Task CancelledDownload_LeavesNoPartialAsComplete_AndRetryRestarts()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var (sftp, q) = await Open(env);
        await using var _ = q; await using var __ = sftp;
        var entry = (await sftp.ListAsync("/home/setplecs/data")).Single(e => e.Name == "large-25MB.bin");
        var j = Assert.Single(await q.EnqueueDownloadAsync(entry, env.Dir, ConflictPolicy.Overwrite, "lab"));
        while (j.BytesDone == 0 && j.IsActive) await Task.Delay(5);
        q.Cancel(j.Id);
        await WaitDone(j);
        Assert.Equal(TransferState.Cancelled, j.State);
        Assert.False(File.Exists(j.DestinationPath));
        Assert.Empty(Directory.GetFiles(env.Dir, "*.part"));

        var retry = await WaitDone(q.Retry(j.Id)!);
        Assert.Equal(j.Id, retry.RetryOf);
        Assert.Equal(TransferState.Completed, retry.State);
        Assert.Equal(25_000_000, new FileInfo(retry.DestinationPath).Length);
    }

    [Fact]
    public async Task FolderDownload_DoesNotFollowSymlinks()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var (sftp, q) = await Open(env);
        await using var _ = q; await using var __ = sftp;
        var data = (await sftp.ListAsync("/home/setplecs")).Single(e => e.Name == "data");
        // Without the large file, to save time: we download the “scripts” subfolder and check the links in “data”.
        var jobs = await q.EnqueueDownloadAsync(data with { }, env.Dir, ConflictPolicy.Overwrite, "lab");
        foreach (var j in jobs) await WaitDone(j, 60000);
        Assert.Contains(jobs, j => j.SourcePath.EndsWith("/loop") && j.State == TransferState.Skipped);
        Assert.Contains(jobs, j => j.SourcePath.EndsWith("/link-hostname") && j.State == TransferState.Skipped);
        Assert.True(File.Exists(Path.Combine(env.Dir, "data", "scripts", "hello.sh")));
    }

    [Fact]
    public async Task ServerWithoutSftp_FailsOnlyFilesPanel_TerminalStillWorks()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var shell = new SshTerminalSession(env.Connector, env.Target(port: Lab.NoSftpPort));
        Assert.True(await shell.ConnectAsync(80, 24));

        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var sftp = new SftpSession(env.Connector, env.Target(port: Lab.NoSftpPort));
        Assert.False(await sftp.ConnectAsync());
        Assert.Equal(SessionError.SubsystemUnavailable, sftp.LastError);

        var o = new OutputCollector(shell);
        shell.Send("echo SIGUE-VIVA\n"u8);
        await o.WaitFor("SIGUE-VIVA\r\n");
        Assert.Equal(SessionState.Connected, shell.State);

        // Retrying files only does not touch the shell.
        env.Ui.Secrets.Enqueue(Lab.Password);
        Assert.False(await sftp.ConnectAsync());
        Assert.Equal(SessionState.Connected, shell.State);
    }
}
