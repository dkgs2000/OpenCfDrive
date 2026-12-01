using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>The files on their way and lately sent or downloaded, as the app lists them.</summary>
public sealed class TransferLogTests
{
    [Fact]
    public void AFile_IsOnItsWay_ThenLatelyDone()
    {
        var kept = new List<Transfer>();
        var log = new TransferLog(ended: kept.Add);
        var id = log.Begin(TransferKind.Upload, "Photos/a.jpg", 100);

        // How far an upload is, is not known until rclone says.
        var active = Assert.Single(log.Now().Active);
        Assert.Equal((id, "a.jpg", "Photos", null), (active.Id, active.Name, active.Folder, active.Bytes));

        log.Progress(id, 40, 10);
        Assert.Equal((40L, 10d), (log.Now().Active[0].Bytes, log.Now().Active[0].Speed));

        log.Done(id);
        Assert.Empty(log.Now().Active);
        var done = Assert.Single(log.Now().Recent);
        Assert.Equal((TransferState.Done, 100L, null), (done.State, done.Bytes, done.Speed));
        Assert.Equal(done, Assert.Single(kept));
    }

    [Fact]
    public void AFailedFile_SaysWhy_AndStaysFailed()
    {
        var log = new TransferLog();
        var id = log.Begin(TransferKind.Download, "a.txt", 100);
        log.Progress(id, 10);
        log.Failed(id, "The server answered 403 Forbidden.");
        log.Done(id); // its end follows

        var failed = Assert.Single(log.Now().Recent);
        Assert.Equal((TransferState.Failed, "The server answered 403 Forbidden.", 10L), (failed.State, failed.Problem, failed.Bytes));
    }

    /// <summary>A download may start anywhere in the file: its speed is of what came, not of how far into the file that is.</summary>
    [Fact]
    public void ADownloadsSpeed_IsOfWhatCame()
    {
        var clock = new Clock();
        var log = new TransferLog(time: clock);
        var id = log.Begin(TransferKind.Download, "big.bin", 2_000_000);
        log.Progress(id, 1_900_000, received: 0);
        clock.Advance(TimeSpan.FromSeconds(2));
        log.Progress(id, 1_940_000, received: 40_000);
        log.Progress(id, 20_000, received: 20_000); // another part

        var active = Assert.Single(log.Now().Active);
        Assert.Equal((20_000L, 30_000d), (active.Bytes, active.Speed));
    }

    /// <summary>What is no longer to be sent is no line, nor one after a restart; what was sent or downloaded stays.</summary>
    [Fact]
    public void WhatIsNotToBeSentAnyMore_LeavesNoLine()
    {
        var folder = Path.Combine(Path.GetTempPath(), "opencfdrive-db", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var store = new SqliteMetadataStore(Path.Combine(folder, "state.db"));
        store.Initialize();
        var log = new TransferLog(store.GetTransfers(), t => store.AddTransfer(t, 50), removed: store.RemoveTransfer);
        log.NotSent("Photos/failed.jpg", 1, TransferState.Failed, "why", DateTimeOffset.UtcNow);
        log.NotSent("Photos/waits.jpg", 1, TransferState.Waiting, null, null);
        log.NotSent("other.txt", 1, TransferState.Failed, "why", null);
        log.Done(log.Begin(TransferKind.Upload, "Photos/sent.jpg", 1));
        log.Failed(log.Begin(TransferKind.Download, "Photos/down.jpg", 1), "why");

        log.RemoveNotSent(path => path.StartsWith("Photos/", StringComparison.Ordinal));

        string[] left = ["down.jpg", "sent.jpg", "other.txt"];
        Assert.Equal(left, log.Now().Recent.Select(t => t.Name));
        Assert.Equal(left, new TransferLog(store.GetTransfers()).Now().Recent.Select(t => t.Name));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void AFileNotTriedAgain_StillSaysWhyItFailed()
    {
        var log = new TransferLog();
        log.NotSent("a.txt", 1, TransferState.Failed, "why", DateTimeOffset.UtcNow);

        log.NoMoreTries("A.txt");

        var line = Assert.Single(log.Now().Recent);
        Assert.Equal((TransferState.Failed, "why", null), (line.State, line.Problem, line.RetryAt));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan time) => _now += time;
    }

    /// <summary>Offline, or stopped: it is still to come, which is no line.</summary>
    [Fact]
    public void ADroppedFile_LeavesNoLine()
    {
        var log = new TransferLog();
        log.Drop(log.Begin(TransferKind.Upload, "a.txt", 100));

        Assert.Empty(log.Now().Active);
        Assert.Empty(log.Now().Recent);
    }

    [Fact]
    public void ADownloadInParts_IsOneLine()
    {
        var log = new TransferLog();

        Assert.Equal(log.Begin(TransferKind.Download, "a.bin", 100), log.Begin(TransferKind.Download, "A.bin", 100));
        Assert.NotEqual(log.Begin(TransferKind.Download, "a.bin", 100), log.Begin(TransferKind.Upload, "a.bin", 100));
        Assert.Equal(2, log.Now().Active.Count);
    }

    [Fact]
    public void AFileThatComesAgain_TakesItsEarlierLinesPlace()
    {
        var log = new TransferLog();
        log.Failed(log.Begin(TransferKind.Upload, "a.txt", 1), "no");
        log.Done(log.Begin(TransferKind.Upload, "b.txt", 1));
        log.Done(log.Begin(TransferKind.Upload, "a.txt", 2));

        Assert.Equal(["a.txt", "b.txt"], log.Now().Recent.Select(t => t.Name));
        Assert.Equal((TransferState.Done, 2L), (log.Now().Recent[0].State, log.Now().Recent[0].Size));
    }

    [Fact]
    public void TheLast50_AreKept_NewestFirst()
    {
        var log = new TransferLog();
        for (var i = 0; i < 60; i++)
        {
            log.Done(log.Begin(TransferKind.Upload, $"{i}.txt", 1));
        }

        Assert.Equal(TransferLog.Capacity, log.Now().Recent.Count);
        Assert.Equal(("59.txt", "10.txt"), (log.Now().Recent[0].Name, log.Now().Recent[^1].Name));
    }

    [Fact]
    public void TheStore_KeepsThemForTheNextRun()
    {
        var folder = Path.Combine(Path.GetTempPath(), "opencfdrive-db", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var store = new SqliteMetadataStore(Path.Combine(folder, "state.db"));
        store.Initialize();
        var log = new TransferLog(store.GetTransfers(), t => store.AddTransfer(t, 3));
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "d.txt" })
        {
            log.Done(log.Begin(TransferKind.Upload, "Photos/" + name, 7));
        }

        log.Failed(log.Begin(TransferKind.Upload, "Photos/C.txt", 8), "why");

        var again = new TransferLog(store.GetTransfers());
        Assert.Equal(["C.txt", "d.txt", "b.txt"], again.Now().Recent.Select(t => t.Name));
        var failed = again.Now().Recent[0];
        Assert.Equal((TransferKind.Upload, TransferState.Failed, 8L, "why"), (failed.Kind, failed.State, failed.Size, failed.Problem));
        Assert.True((DateTimeOffset.UtcNow - failed.Time).Duration() < TimeSpan.FromMinutes(1));

        // A new one's number is not one of theirs.
        Assert.DoesNotContain(again.Begin(TransferKind.Upload, "e.txt", 1), again.Now().Recent.Select(t => t.Id));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }
}
