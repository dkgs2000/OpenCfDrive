using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>When a file another program holds open is copied, and when the copy is thrown away.</summary>
public sealed class OpenFileCopiesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-open-copy", Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new();

    private string CopyFolder => Path.Combine(_folder, "copies");

    private string FilePath => Path.Combine(_folder, "model.rvt");

    public OpenFileCopiesTests() => Directory.CreateDirectory(_folder);

    private OpenFileCopies Copies(Func<string, long>? freeSpace = null) => new(CopyFolder, _time, freeSpace);

    /// <summary>The file open for writing, as the program that works in it holds it.</summary>
    private FileStream Hold(string content, FileShare share = FileShare.Read)
    {
        var file = new FileStream(FilePath, FileMode.Create, FileAccess.ReadWrite, share);
        Write(file, content);
        return file;
    }

    private static void Write(FileStream file, string content)
    {
        file.Position = 0;
        file.Write(System.Text.Encoding.UTF8.GetBytes(content));
        file.Flush(flushToDisk: true);
    }

    /// <summary>The settle time passes for a file looked at now.</summary>
    private void Settle(OpenFileCopies copies)
    {
        copies.SettlesIn(FilePath);
        _time.Pass(OpenFileCopies.SettleTime);
    }

    private bool NothingLeft() => !Directory.Exists(CopyFolder) || Directory.GetFileSystemEntries(CopyFolder).Length == 0;

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite)]
    public async Task ASettledFile_IsCopied_UnderItsName_WithItsTime(FileShare share)
    {
        var copies = Copies();
        using var held = Hold("one version", share);
        Settle(copies);

        using (var copy = await copies.TakeAsync(FilePath, CancellationToken.None))
        {
            Assert.Equal("model.rvt", Path.GetFileName(copy.Path));
            Assert.Equal("one version", File.ReadAllText(copy.Path));
            Assert.Equal(File.GetLastWriteTimeUtc(held.SafeFileHandle), File.GetLastWriteTimeUtc(copy.Path));
        }

        Assert.True(NothingLeft());
    }

    [Fact]
    public async Task AFile_IsNotCopied_BeforeItHasBeenAsItIsForTheSettleTime()
    {
        var copies = Copies();
        using var held = Hold("first");
        Assert.Equal(OpenFileCopies.SettleTime, copies.SettlesIn(FilePath));
        _time.Pass(TimeSpan.FromSeconds(9));
        await Assert.ThrowsAsync<NotSettledException>(() => copies.TakeAsync(FilePath, CancellationToken.None));

        // Written again: the time starts over.
        Write(held, "first and more");
        Assert.Equal(OpenFileCopies.SettleTime, copies.SettlesIn(FilePath));
        _time.Pass(TimeSpan.FromSeconds(9));
        await Assert.ThrowsAsync<NotSettledException>(() => copies.TakeAsync(FilePath, CancellationToken.None));

        _time.Pass(TimeSpan.FromSeconds(1));
        using var copy = await copies.TakeAsync(FilePath, CancellationToken.None);
        Assert.Equal("first and more", File.ReadAllText(copy.Path));
    }

    /// <summary>Also a change that leaves the size and write time as they were: the second read tells it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeWhileItIsCopied_ThrowsTheCopyAway(bool keepsSizeAndTime)
    {
        var copies = Copies();
        using var held = Hold("as it was");
        Settle(copies);
        var time = File.GetLastWriteTimeUtc(held.SafeFileHandle);
        copies.AfterCopy = () =>
        {
            Write(held, keepsSizeAndTime ? "as it now" : "as it is now, longer");
            if (keepsSizeAndTime)
            {
                File.SetLastWriteTimeUtc(held.SafeFileHandle, time);
            }
        };

        await Assert.ThrowsAsync<NotSettledException>(() => copies.TakeAsync(FilePath, CancellationToken.None));

        Assert.True(NothingLeft());
        Assert.True(copies.SettlesIn(FilePath) > TimeSpan.Zero, "It is tried again at once.");
    }

    [Fact]
    public async Task WithoutSpaceForTheCopy_ItWaits()
    {
        var copies = Copies(_ => 1024);
        using var held = Hold("content");
        Settle(copies);

        var waits = await Assert.ThrowsAsync<NotSettledException>(() => copies.TakeAsync(FilePath, CancellationToken.None));

        Assert.Contains("space", waits.Message);
        Assert.True(NothingLeft());
        Assert.True(copies.SettlesIn(FilePath) > TimeSpan.Zero);
    }

    [Fact]
    public async Task AFileNotSharedForReading_Waits_AndTheCopyIsRemovedWhenCancelled()
    {
        var copies = Copies();
        using (Hold("content", FileShare.None))
        {
            Settle(copies);
            var refused = await Assert.ThrowsAsync<IOException>(() => copies.TakeAsync(FilePath, CancellationToken.None));
            Assert.Equal(32, refused.HResult & 0xFFFF);
        }

        using var held = Hold("content, again");
        Settle(copies);
        using var cancelled = new CancellationTokenSource();
        copies.AfterCopy = cancelled.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copies.TakeAsync(FilePath, cancelled.Token));
        Assert.True(NothingLeft());
    }

    [Fact]
    public void Leftovers_AreRemoved_AndNothingElse()
    {
        var leftover = Path.Combine(CopyFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "model.rvt"), "left");
        var other = Directory.CreateDirectory(Path.Combine(CopyFolder, "not-a-copy"));

        Copies().RemoveLeftovers();

        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(other.FullName));
    }

    [Theory]
    [InlineData(@"C:\a\Drive", @"C:\a\data\state\x.db", @"C:\a\data\state\open-copies-")]
    [InlineData(@"D:\a\Drive", @"C:\a\data\state\x.db", @"D:\a\.opencfdrive-open-copies-")]
    [InlineData(@"C:\a\Drive", @"C:\a\Drive\state.db", @"C:\a\.opencfdrive-open-copies-")]
    public void TheCopies_GoOutsideTheDrive_OnItsVolume(string root, string database, string expected)
    {
        var folder = OpenFileCopies.FolderFor(root, database);

        Assert.StartsWith(expected, folder);
        Assert.False(folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }
}
