using System.Runtime.InteropServices;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Pins how the engine's placeholder updates behave on the real platform:
/// a server-side change (CloudPlaceholderService.UpdateFromRemote) drops the
/// local copy and the next read fetches the new content; a rename and the
/// identity update after it neither download the file nor clear in-sync.
/// </summary>
public class UpdatePlaceholderContractTest(ITestOutputHelper output)
{
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateFromRemote_DropsTheLocalCopy_AndTheNextReadGetsNewContent(bool hydrateFirst)
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (hydrateFirst)
            {
                Assert.Equal("old-content", File.ReadAllText(path));
                Assert.Equal(1, fetches());

                // An edited file, uploaded and marked in sync again by the
                // engine. Whether the edit cleared in-sync is not relied on:
                // Windows does not do it for every write.
                File.AppendAllText(path, "-edited");
                Assert.True(placeholders.MarkInSync(path, CloudPlaceholderService.BuildFileIdentity("file.txt")), "MarkInSync failed.");
                Assert.True(placeholders.QueryState(path).InSync, "MarkInSync did not set in-sync.");
                Assert.Equal("old-content-edited", File.ReadAllText(path));
            }

            content = Encoding.UTF8.GetBytes("new-content-from-server");
            var before = fetches();
            var hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow);
            output.WriteLine($"UpdateFromRemote -> {HResult.Describe(hr)}, fetches {fetches() - before}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.Equal(before, fetches());
            Assert.True(placeholders.QueryState(path).InSync, "UpdateFromRemote did not leave the file in sync.");

            Assert.Equal(content.Length, new FileInfo(path).Length);
            Assert.Equal(0, GetOnDiskSize(path));
            Assert.Equal("new-content-from-server", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// The server's file is empty now. Windows skips a size of 0 unless told
    /// not to (CF_UPDATE_FLAG_PASSTHROUGH_FS_METADATA): the file then kept its
    /// old size, with nothing on the server to fill it.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateFromRemote_ToAnEmptyFile_LeavesItEmpty(bool downloaded)
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (downloaded)
            {
                Assert.Equal("old-content", File.ReadAllText(path));
            }

            content = [];
            var modified = DateTimeOffset.UtcNow.AddMinutes(-5);
            var attributes = File.GetAttributes(path) & (FileAttributes.Archive | FileAttributes.ReadOnly | FileAttributes.Hidden);
            var before = fetches();
            var hr = placeholders.UpdateFromRemote(
                path, 0, modified, discardLocalChanges: true, unchangedFrom: CloudPlaceholderService.LocalVersion(path));
            output.WriteLine($"UpdateFromRemote to 0 bytes -> {HResult.Describe(hr)}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");

            Assert.Equal(0, new FileInfo(path).Length);
            Assert.Equal("", File.ReadAllText(path));
            Assert.Equal(before, fetches());
            Assert.Equal(modified.UtcDateTime, File.GetLastWriteTimeUtc(path));
            Assert.Equal(attributes, File.GetAttributes(path) & (FileAttributes.Archive | FileAttributes.ReadOnly | FileAttributes.Hidden));
            var state = placeholders.QueryState(path);
            Assert.True(state.IsPlaceholder && state.InSync, "The emptied file is no placeholder in sync.");

            // And it takes the next version as any file does.
            content = Encoding.UTF8.GetBytes("filled again");
            Assert.True(CfApi.Succeeded(placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow)));
            Assert.Equal("filled again", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// A read returns only once the whole file is here: on disk, and no
    /// longer marked to be downloaded (RECALL_ON_DATA_ACCESS). The drive
    /// registers FULL hydration, as Nextcloud and OneDrive do. With PARTIAL
    /// (which Windows runs as PROGRESSIVE) the read was let through as soon
    /// as its bytes arrived and the download finished a moment later, and a
    /// write in between could lose the downloaded bytes: the file then read
    /// back as zeros followed by what was written (seen on CI in the read and
    /// append above, and in UpdateFromRemote_UnchangedFrom_RefusesAFileSavedSince).
    /// So that the read itself is what downloads the file, nothing else may
    /// download it first: an on-access scanner (Defender's, on a PC; CI
    /// runners have it off) downloads a file when a program opens it for
    /// reading, and after a write handle to it closes. So the read is through
    /// a handle opened while the file was still on disk (as a program that
    /// keeps a file open reads it again), and the file is freed up meanwhile
    /// through a handle without data access.
    /// </summary>
    [SkippableFact]
    public void ARead_ReturnsOnlyOnceTheWholeFileIsHere()
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            Assert.Equal("old-content", File.ReadAllText(path));

            // One read call, checked at once: a second read (at the end of
            // the file) gave the platform time to finish.
            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            var hr = FreeUpWithoutDataAccess(path);
            Assert.True(CfApi.Succeeded(hr), $"Freeing up space failed with {HResult.Describe(hr)}");
            Assert.False(CloudPlaceholderService.HasLocalData(path), "Freeing up space left the file on disk.");

            var before = fetches();
            var buffer = new byte[64];
            var read = reader.Read(buffer);
            var finished = CloudPlaceholderService.HasLocalData(path);

            Assert.Equal("old-content", Encoding.UTF8.GetString(buffer, 0, read));
            Assert.Equal(before + 1, fetches());
            Assert.True(finished, "The read returned before the platform finished downloading the file.");
            Assert.False(placeholders.QueryState(path).Partial, "The file is not all on disk after a read of all of it.");
        });
    }

    /// <summary>Frees up a file's space through a handle that has no data access (WRITE_DAC), which a scanner does not look at.</summary>
    private static int FreeUpWithoutDataAccess(string path)
    {
        const uint writeDac = 0x00040000;
        const uint shareAll = 7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, writeDac, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return Marshal.GetHRForLastWin32Error();
        }

        return CfApi.CfUpdatePlaceholder(
            handle.DangerousGetHandle(), IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, 0,
            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [SkippableFact]
    public void UpdateFromRemote_DiscardingLocalChanges_ReplacesAnEditedFile()
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            Assert.Equal("old-content", File.ReadAllText(path));
            File.AppendAllText(path, "-edited");

            // Server wins: the edit is dropped (in sync or not, see
            // SizeAndWriteTime_StayAsSynced_UntilTheFileIsEdited) and the
            // server's version is what the next read gets.
            content = Encoding.UTF8.GetBytes("new-content-from-server");
            var hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true);
            output.WriteLine($"UpdateFromRemote(discard) on an edited file -> {HResult.Describe(hr)}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.True(placeholders.QueryState(path).InSync, "The replaced file is not in sync.");
            Assert.Equal(0, GetOnDiskSize(path));
            Assert.Equal("new-content-from-server", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// What the engine tells an edit by besides in-sync, which Windows does
    /// not clear for every write (an append starting on a page boundary
    /// leaves it set): the file's size and write time. Downloading the file
    /// and freeing up its space keep both, and a server update sets them to
    /// exactly the server's, which is what the store records.
    /// </summary>
    [SkippableFact]
    public void SizeAndWriteTime_StayAsSynced_UntilTheFileIsEdited()
    {
        var content = Encoding.UTF8.GetBytes("synced-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            var synced = SizeAndWriteTime(path);

            Assert.Equal("synced-content", File.ReadAllText(path));
            Assert.Equal(synced, SizeAndWriteTime(path));

            Assert.True(placeholders.Dehydrate(path, content.Length), "Freeing up space failed.");
            Assert.Equal(synced, SizeAndWriteTime(path));

            var serverTime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234567);
            content = Encoding.UTF8.GetBytes("server-version");
            var hr = placeholders.UpdateFromRemote(path, content.Length, serverTime);
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.Equal((content.Length, serverTime.UtcDateTime), SizeAndWriteTime(path));

            Assert.Equal("server-version", File.ReadAllText(path));
            Assert.Equal((content.Length, serverTime.UtcDateTime), SizeAndWriteTime(path));

            File.AppendAllText(path, "-edited");
            Assert.NotEqual((content.Length, serverTime.UtcDateTime), SizeAndWriteTime(path));
        });
    }

    private static (long Length, DateTime WriteUtc) SizeAndWriteTime(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>
    /// A conflict's last step: the server's version replaces the file only
    /// if it still has the size and write time it had when the engine looked
    /// at it (and kept it as a copy). A save made since is refused and stays;
    /// an Explorer state shown meanwhile is no change; a file open in another
    /// program is left as it is; a plain file made a placeholder first keeps
    /// its size and write time, so it is replaced.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateFromRemote_UnchangedFrom_RefusesAFileSavedSince(bool plainFile)
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (plainFile)
            {
                // Saved by replacing it, as many programs do.
                File.Delete(path);
                File.WriteAllText(path, "old-content-edited");
                Assert.False(placeholders.QueryState(path).IsPlaceholder);
            }
            else
            {
                Assert.Equal("old-content", File.ReadAllText(path));
                File.AppendAllText(path, "-edited");
            }

            var looked = CloudPlaceholderService.LocalVersion(path)!.Value;
            new ShellItemStateWriter().ApplyAsync(path, ItemState.WaitingToUpload, CancellationToken.None).GetAwaiter().GetResult();
            if (plainFile)
            {
                Assert.True(placeholders.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity("file.txt"), markInSync: false));
                Assert.Equal(looked, CloudPlaceholderService.LocalVersion(path));
            }

            content = Encoding.UTF8.GetBytes("new-content-from-server");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var inUse = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked);
                output.WriteLine($"open in another program -> {HResult.Describe(inUse)}");
                Assert.False(CfApi.Succeeded(inUse), "A file open in another program was replaced.");
            }

            Assert.Equal("old-content-edited", File.ReadAllText(path));

            File.AppendAllText(path, "-again");
            var hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked);
            output.WriteLine($"saved again since -> {HResult.Describe(hr)}");
            Assert.Equal(CloudPlaceholderService.ChangedSinceLookedAt, hr);
            Assert.Equal("old-content-edited-again", File.ReadAllText(path));

            hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: CloudPlaceholderService.LocalVersion(path));
            output.WriteLine($"unchanged since -> {HResult.Describe(hr)}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.True(placeholders.QueryState(path).Partial, "The replaced file still has its local data.");
            Assert.Equal("new-content-from-server", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// What makes the check in the step that replaces a file sound (the
    /// size and write time UpdateFromRemote compares): that step runs through
    /// CfOpenFileWithOplock's exclusive handle, which shares nothing. The
    /// platform gives none while another program has the file open (even one
    /// sharing everything, which the handle that is not exclusive does not
    /// refuse), and while it is held another program cannot open the file. So
    /// between the check and the replace no one can write to it. Attribute
    /// lookups (as Explorer makes) still work meanwhile, and the handle can be
    /// asked the file's size and write time.
    /// </summary>
    [SkippableFact]
    public void TheExclusiveHandle_IsNotGivenWhileTheFileIsOpen_AndKeepsOthersOut()
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            Assert.Equal("old-content", File.ReadAllText(path));
            // As WithWin32Handle opens it: without write access.
            const CF_OPEN_FILE_FLAGS exclusive = CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE;

            foreach (var share in new[] { FileShare.ReadWrite | FileShare.Delete, FileShare.Read })
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, share))
                {
                    var refused = CfApi.CfOpenFileWithOplock(path, exclusive, out var given);
                    output.WriteLine($"exclusive open while another program has it open ({share}) -> {HResult.Describe(refused)}");
                    if (given != IntPtr.Zero)
                    {
                        CfApi.CfCloseHandle(given);
                    }

                    Assert.Equal(SharingViolation, refused);
                }
            }

            var hr = CfApi.CfOpenFileWithOplock(path, exclusive, out var handle);
            Assert.True(CfApi.Succeeded(hr), $"CfOpenFileWithOplock failed with {HResult.Describe(hr)}");
            try
            {
                Assert.True(CfApi.CfReferenceProtectedHandle(handle), "The protected handle could not be referenced.");
                Task<string> other;
                try
                {
                    // An open that does not wait for the handle is refused; a
                    // plain one (as programs make) waits until it is let go.
                    var status = OpenWithoutWaiting(path, out var probe);
                    if (probe != IntPtr.Zero)
                    {
                        NtClose(probe);
                    }

                    output.WriteLine($"an open that does not wait, while the handle is held -> 0x{status:X8}");
                    Assert.Equal(StatusSharingViolation, status);
                    // As File.ReadAllText opens: sharing reading only, which
                    // a write handle that is still open would refuse.
                    other = Task.Run(() =>
                    {
                        try
                        {
                            File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose();
                            return "opened";
                        }
                        catch (Exception ex)
                        {
                            return ex.Message;
                        }
                    });
                    Assert.Equal(content.Length, new FileInfo(path).Length);

                    var win32 = CfApi.CfGetWin32HandleFromProtectedHandle(handle);
                    Assert.True(GetFileInformationByHandle(win32, out var info), $"The handle could not be asked the file's size and time: {Marshal.GetLastWin32Error()}");
                    Assert.Equal(content.Length, ((long)info.FileSizeHigh << 32) | info.FileSizeLow);
                }
                finally
                {
                    CfApi.CfReleaseProtectedHandle(handle);
                }

                // Let go: the waiting open gets the file, and the platform
                // closes the handle for it (its oplock is broken).
                Assert.True(other.Wait(TimeSpan.FromSeconds(10)), "The open waiting for the handle did not finish once it was let go.");
                Assert.Equal("opened", other.Result);
                Assert.False(CfApi.CfReferenceProtectedHandle(handle), "The handle is still usable after another program opened the file.");
            }
            finally
            {
                CfApi.CfCloseHandle(handle);
            }

            Assert.Equal("old-content", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// Making a file a placeholder (as after its first upload) keeps no
    /// program out of it. It went through a Cloud Files handle with write
    /// access, which shares everything but still refuses, at once and
    /// without waiting, every program that opens the file without sharing
    /// writing, as cmd's "echo &gt;" and .NET's File methods do: an edit saved
    /// right after the upload failed as "in use" (seen on CI in
    /// UploadContractTests.AnotherPcsVersionThatLandsRightAfter_IsKept).
    /// Sharing is checked both ways, so it is pinned from the other side: a
    /// file a program has open so is still converted. The conversion goes
    /// through a handle without data access, as Nextcloud's does, which
    /// Windows leaves out of the sharing check.
    /// </summary>
    [SkippableTheory]
    [InlineData(FileAccess.Write)]
    [InlineData(FileAccess.Read)]
    public void ConvertToPlaceholder_KeepsNoProgramOut(FileAccess access)
    {
        RunInSyncRoot(() => [], (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "new.txt");
            File.WriteAllText(path, "first");
            using (var program = new FileStream(path, FileMode.Open, access, FileShare.Read))
            {
                Assert.True(
                    placeholders.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity("new.txt"), markInSync: true),
                    $"A file open in another program ({access}, sharing reading only) was not made a placeholder.");
                var state = placeholders.QueryState(path);
                Assert.True(state is { IsPlaceholder: true, InSync: true }, "The file is not a placeholder in sync.");
                if (access == FileAccess.Write)
                {
                    program.Write("edited"u8);
                }
            }

            Assert.Equal(access == FileAccess.Write ? "edited" : "first", File.ReadAllText(path));
            Assert.Equal(0, fetches());
        });
    }

    /// <summary>
    /// A read-only file (git writes its objects so, and anyone can mark a
    /// file so) is made a placeholder after its first upload, and stays
    /// read-only. Through a handle with write access, which Windows refuses
    /// for a read-only file, it stayed a plain file, and every start found it
    /// again as a change.
    /// </summary>
    [SkippableFact]
    public void ConvertToPlaceholder_MakesAReadOnlyFileAPlaceholder()
    {
        RunInSyncRoot(() => [], (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "object");
            File.WriteAllText(path, "blob");
            WhileReadOnly(path, () =>
            {
                Assert.True(
                    placeholders.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity("object"), markInSync: true),
                    "A read-only file was not made a placeholder.");
                Assert.True(placeholders.QueryState(path) is { IsPlaceholder: true, InSync: true }, "The file is not a placeholder in sync.");
                Assert.True(IsReadOnly(path), "The file is no longer read-only.");
            });

            Assert.Equal("blob", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// A downloaded read-only file takes the server's version, checked first
    /// or not, and stays read-only. Windows refuses a Cloud Files handle with
    /// write access to a read-only file (E_ACCESSDENIED), so the update goes
    /// through one without it, as Nextcloud's does (CF_OPEN_FILE_FLAG_NONE).
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateFromRemote_ReplacesADownloadedReadOnlyFile_AndKeepsItReadOnly(bool checkedFirst)
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            Assert.Equal("old-content", File.ReadAllText(path));
            WhileReadOnly(path, () =>
            {
                var looked = CloudPlaceholderService.LocalVersion(path);
                content = Encoding.UTF8.GetBytes("new-content-from-server");
                var hr = placeholders.UpdateFromRemote(
                    path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: checkedFirst ? looked : null);
                output.WriteLine($"UpdateFromRemote on a downloaded read-only file (checked first: {checkedFirst}) -> {HResult.Describe(hr)}");
                Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
                Assert.True(placeholders.QueryState(path).InSync, "The replaced file is not in sync.");
                Assert.Equal(0, GetOnDiskSize(path));
                Assert.True(IsReadOnly(path), "The file is no longer read-only.");
                Assert.Equal("new-content-from-server", File.ReadAllText(path));
            });
        });
    }

    /// <summary>
    /// Windows refuses to replace what a file set to "Always keep on this
    /// device" holds, downloaded or not, unless its pin is taken off first.
    /// UpdateFromRemote does that where it is asked to, the pin is back
    /// afterwards, and with a refill the new content is there as well.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateFromRemote_OfAKeptFile_IsRefused_UnlessAskedFor_AndItStaysKept(bool downloaded)
    {
        const FileAttributes pinned = (FileAttributes)0x00080000;
        const int errorCloudFilePinned = unchecked((int)0x80070188);
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (downloaded)
            {
                Assert.Equal("old-content", File.ReadAllText(path));
            }

            File.SetAttributes(path, File.GetAttributes(path) | pinned);
            var looked = CloudPlaceholderService.LocalVersion(path);
            content = Encoding.UTF8.GetBytes("new-content-from-server");

            var hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked);
            output.WriteLine($"UpdateFromRemote on a kept file -> {HResult.Describe(hr)}");
            Assert.Equal(errorCloudFilePinned, hr);
            Assert.False(placeholders.Dehydrate(path, new FileInfo(path).Length), "A kept file was freed up.");
            Assert.Equal(downloaded, CloudPlaceholderService.HasLocalData(path));

            // Told of the new version before its content is there: if the
            // download breaks off, the file is known for what it is.
            var before = fetches();
            (long Size, int Fetches)? told = null;
            hr = placeholders.UpdateFromRemote(
                path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked, evenKept: true,
                refilling: downloaded ? () => told = (new FileInfo(path).Length, fetches() - before) : null);
            Assert.Equal(downloaded ? (content.Length, 0) : null, told);
            output.WriteLine($"...asked for -> {HResult.Describe(hr)}, fetches {fetches() - before}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.True((File.GetAttributes(path) & pinned) != 0, "The file is not kept on this device any more.");
            Assert.True(placeholders.QueryState(path).InSync, "The replaced file is not in sync.");
            Assert.Equal(downloaded, CloudPlaceholderService.HasLocalData(path));
            Assert.Equal(downloaded ? 1 : 0, fetches() - before);
            Assert.Equal("new-content-from-server", File.ReadAllText(path));
        });
    }

    /// <summary>
    /// Free up space frees a downloaded read-only file, and the file stays
    /// read-only. It went through a Cloud Files handle with write access.
    /// </summary>
    [SkippableFact]
    public void Dehydrate_FreesADownloadedReadOnlyFile_AndKeepsItReadOnly()
    {
        var content = Encoding.UTF8.GetBytes("old-content");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            Assert.Equal("old-content", File.ReadAllText(path));
            WhileReadOnly(path, () =>
            {
                Assert.True(placeholders.Dehydrate(path, new FileInfo(path).Length), "Freeing up space failed for a read-only file.");
                Assert.False(CloudPlaceholderService.HasLocalData(path), "Freeing up space left the file on disk.");
                Assert.True(IsReadOnly(path), "The file is no longer read-only.");
                Assert.Equal("old-content", File.ReadAllText(path));
            });
        });
    }

    private static bool IsReadOnly(string path) => (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;

    /// <summary>Runs <paramref name="test"/> while the file is read-only; made writable again after, so the test drive can be deleted.</summary>
    private static void WhileReadOnly(string path, Action test)
    {
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            test();
        }
        finally
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
    }

    private static readonly int SharingViolation = unchecked((int)0x80070020);
    private const int StatusSharingViolation = unchecked((int)0xC0000043);

    /// <summary>Opens the file for reading with FILE_COMPLETE_IF_OPLOCKED: at once, where a plain open waits for an oplock break.</summary>
    private static int OpenWithoutWaiting(string path, out IntPtr handle)
    {
        var name = @"\??\" + path;
        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UNICODE_STRING>());
        try
        {
            Marshal.StructureToPtr(new UNICODE_STRING { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = buffer }, unicode, false);
            var attributes = new OBJECT_ATTRIBUTES
            {
                Length = Marshal.SizeOf<OBJECT_ATTRIBUTES>(),
                ObjectName = unicode,
                Attributes = 0x40, // OBJ_CASE_INSENSITIVE
            };
            const uint access = 0x0001 | 0x0080 | 0x00100000;          // FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE
            const uint options = 0x0040 | 0x0020 | 0x0100;            // NON_DIRECTORY_FILE | SYNCHRONOUS_IO_NONALERT | COMPLETE_IF_OPLOCKED
            return NtCreateFile(out handle, access, ref attributes, out _, IntPtr.Zero, 0, 7, 1, options, IntPtr.Zero, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OBJECT_ATTRIBUTES
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out IntPtr handle,
        uint desiredAccess,
        ref OBJECT_ATTRIBUTES objectAttributes,
        out IO_STATUS_BLOCK ioStatus,
        IntPtr allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("ntdll.dll")]
    private static extern int NtClose(IntPtr handle);

    // FILETIMEs are two DWORDs: 4-byte aligned.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(IntPtr handle, out BY_HANDLE_FILE_INFORMATION info);

    [SkippableFact]
    public void UpdateFromRemote_OnAPartlyDownloadedFile_DownloadsNothingMore()
    {
        var content = new byte[1024 * 1024];
        Random.Shared.NextBytes(content);
        var limit = long.MaxValue;

        RunInSyncRoot(() => content, deliverAtMost: () => limit, test: (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");

            // The platform asks for whole files, so a partly downloaded one
            // is what a download that broke off leaves: 64 KB, then a failure.
            limit = 64 * 1024;
            Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(path));
            limit = long.MaxValue;

            var onDisk = GetOnDiskSize(path);
            output.WriteLine($"after a broken-off download: partial={placeholders.QueryState(path).Partial} on disk={onDisk}");
            Assert.True(placeholders.QueryState(path).Partial, "The whole file was downloaded.");
            Assert.True(onDisk > 0, "Nothing was downloaded.");

            var before = fetches();
            var hr = placeholders.UpdateFromRemote(path, 123, DateTimeOffset.UtcNow);
            output.WriteLine($"UpdateFromRemote -> {HResult.Describe(hr)}, fetches {fetches() - before}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.Equal(before, fetches());
            Assert.Equal(123, new FileInfo(path).Length);
            Assert.Equal(0, GetOnDiskSize(path));
            Assert.True(placeholders.QueryState(path).InSync, "UpdateFromRemote did not leave the file in sync.");
        });
    }

    /// <summary>
    /// A file that is not fully on disk (online-only, or a download that broke
    /// off) holds nothing local (see AWrite_ToAFileNotFullyOnDisk_DownloadsAllOfItFirst),
    /// but a program that has it open can have a write waiting for the
    /// download that write starts, which could land between the check and the
    /// replace. So replacing it is refused while another program has it open,
    /// as for a file that is fully on disk, and it downloads nothing either way.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateFromRemote_UnchangedFrom_RefusesAFileNotFullyOnDiskWhileOpenInAnotherProgram(bool brokenOff)
    {
        var content = new byte[1024 * 1024];
        Random.Shared.NextBytes(content);
        var limit = long.MaxValue;

        RunInSyncRoot(() => content, deliverAtMost: () => limit, test: (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (brokenOff)
            {
                limit = 64 * 1024;
                Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(path));
                limit = long.MaxValue;
            }

            var before = fetches();
            var looked = CloudPlaceholderService.LocalVersion(path)!.Value;
            using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.True(placeholders.QueryState(path).Partial, "Opening the file for writing downloaded all of it.");

                var inUse = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked);
                output.WriteLine($"open in another program -> {HResult.Describe(inUse)}");
                Assert.Equal(SharingViolation, inUse);
                Assert.Equal(looked, CloudPlaceholderService.LocalVersion(path));
            }

            Assert.Equal(before, fetches());
            Assert.True(placeholders.QueryState(path).Partial, "The file was downloaded.");

            var hr = placeholders.UpdateFromRemote(path, content.Length, DateTimeOffset.UtcNow, discardLocalChanges: true, unchangedFrom: looked);
            output.WriteLine($"no longer open -> {HResult.Describe(hr)}, fetches {fetches() - before}");
            Assert.True(CfApi.Succeeded(hr), $"UpdateFromRemote failed with {HResult.Describe(hr)}");
            Assert.Equal(before, fetches());
            Assert.Equal(content.Length, new FileInfo(path).Length);
            Assert.Equal(0, GetOnDiskSize(path));
            Assert.True(placeholders.QueryState(path).InSync, "UpdateFromRemote did not leave the file in sync.");
        });
    }

    /// <summary>
    /// Why a file that is not fully on disk holds nothing local: a program's
    /// write to it makes Windows download all of it first (FULL hydration,
    /// see SyncRootRegistrar), and the write then lands on the whole file.
    /// With PARTIAL the write went in with nothing downloaded, and for a
    /// file of 70 KB the written bytes were lost once it was read.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWrite_ToAFileNotFullyOnDisk_DownloadsAllOfItFirst(bool brokenOff)
    {
        var content = new byte[1024 * 1024];
        Random.Shared.NextBytes(content);
        var limit = long.MaxValue;

        RunInSyncRoot(() => content, deliverAtMost: () => limit, test: (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (brokenOff)
            {
                limit = 64 * 1024;
                Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(path));
                limit = long.MaxValue;
            }

            Assert.True(placeholders.QueryState(path).Partial, "The file is already all on disk.");
            var edit = Encoding.UTF8.GetBytes("-edited");
            using (var program = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                program.Seek(0, SeekOrigin.End);
                program.Write(edit);
                program.Flush();
                Assert.False(placeholders.QueryState(path).Partial, "The write went in without the file being downloaded.");
                Assert.True(CloudPlaceholderService.HasLocalData(path), "The write went in before the download finished.");
            }

            Assert.Equal(content.Concat(edit).ToArray(), File.ReadAllBytes(path));
        });
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rename_ClearsInSync_AndMarkInSyncRestoresItWithoutDownloading(bool hydrateFirst)
    {
        var content = Encoding.UTF8.GetBytes("rename-me");

        RunInSyncRoot(() => content, (syncRoot, placeholders, fetches) =>
        {
            var path = Path.Combine(syncRoot, "file.txt");
            if (hydrateFirst)
            {
                Assert.Equal("rename-me", File.ReadAllText(path));
            }

            Assert.True(placeholders.QueryState(path).InSync, "A new placeholder should be in sync.");
            var before = fetches();

            // The platform clears in-sync on a rename: the provider is meant
            // to carry the rename to the server, then mark the file again.
            var renamed = Path.Combine(syncRoot, "renamed.txt");
            File.Move(path, renamed);
            Assert.False(placeholders.QueryState(renamed).InSync, "A rename no longer clears in-sync.");

            var marked = placeholders.MarkInSync(renamed, CloudPlaceholderService.BuildFileIdentity("renamed.txt"));
            output.WriteLine($"MarkInSync after rename: ok={marked} fetches={fetches() - before}");
            Assert.True(marked, "MarkInSync failed.");
            Assert.True(placeholders.QueryState(renamed).InSync, "MarkInSync did not set in-sync.");

            // A new identity alone (the files inside a renamed folder) keeps
            // in-sync as it is.
            Assert.True(
                placeholders.UpdateFileIdentity(renamed, CloudPlaceholderService.BuildFileIdentity("other.txt")),
                "UpdateFileIdentity failed.");
            Assert.True(placeholders.QueryState(renamed).InSync, "UpdateFileIdentity cleared in-sync.");

            Assert.Equal(before, fetches());
            Assert.Equal(hydrateFirst ? content.Length : 0, GetOnDiskSize(renamed));
        });
    }

    /// <summary>
    /// Registers a throwaway sync root with one dehydrated placeholder,
    /// file.txt, whose FETCH_DATA answers with <paramref name="content"/>'s
    /// current value, then runs <paramref name="test"/> with a fetch counter.
    /// With <paramref name="deliverAtMost"/>, a request sends that many bytes
    /// and fails the rest, as a download that broke off.
    /// </summary>
    private static void RunInSyncRoot(
        Func<byte[]> content,
        Action<string, CloudPlaceholderService, Func<int>> test,
        Func<long>? deliverAtMost = null)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-update", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        Directory.CreateDirectory(syncRoot);

        var fetches = 0;

        var registrar = new SyncRootRegistrar();
        Assert.True(registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);

        // Sends exactly the range Windows asks for, so partial reads stay partial.
        var callback = new CF_CALLBACK((infoPtr, parametersPtr) =>
        {
            Interlocked.Increment(ref fetches);
            var info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(infoPtr);
            var fetch = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(parametersPtr).FetchData;
            var current = content();
            var offset = (int)fetch.RequiredFileOffset;
            var length = (int)Math.Min(fetch.RequiredLength, current.Length - offset);
            var sent = (int)Math.Min(length, deliverAtMost?.Invoke() ?? long.MaxValue);
            var buffer = Marshal.AllocHGlobal(Math.Max(length, 1));
            try
            {
                Marshal.Copy(current, offset, buffer, length);
                Transfer(info, buffer, offset, sent, 0);
                if (sent < length)
                {
                    Transfer(info, IntPtr.Zero, offset + sent, length - sent, unchecked((int)0xC0000001));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        });

        var table = new[]
        {
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA,
                Callback = Marshal.GetFunctionPointerForDelegate(callback),
            },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE },
        };

        Assert.True(CfApi.Succeeded(CfApi.CfConnectSyncRoot(
            syncRoot, table, IntPtr.Zero, CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE, out var key)));

        try
        {
            var placeholders = new CloudPlaceholderService();
            var created = placeholders.CreatePlaceholders(syncRoot,
            [
                new RcloneItemMetadata("file.txt", "file.txt", content().Length, DateTimeOffset.UtcNow.AddHours(-1), IsDirectory: false),
            ]);
            Assert.Equal(1, created.Created);

            test(syncRoot, placeholders, () => Volatile.Read(ref fetches));
        }
        finally
        {
            CfApi.CfDisconnectSyncRoot(key);
            registrar.Unregister(syncRoot);
            GC.KeepAlive(callback);

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }
    }

    /// <summary>
    /// Bytes actually allocated on disk. A dehydrated placeholder reports its
    /// full logical size through <see cref="FileInfo.Length"/> but zero here.
    /// </summary>
    private static long GetOnDiskSize(string localPath)
    {
        var low = GetCompressedFileSizeW(localPath, out var high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
        {
            return -1;
        }

        return ((long)high << 32) + low;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

    private static void Transfer(CF_CALLBACK_INFO info, IntPtr buffer, long offset, long length, int status)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
        };
        var opParams = new CF_OPERATION_PARAMETERS
        {
            ParamSize = 8 + (uint)Marshal.SizeOf<CF_OPERATION_TRANSFER_DATA>(),
            TransferData = new CF_OPERATION_TRANSFER_DATA
            {
                CompletionStatus = status,
                Buffer = buffer,
                Offset = offset,
                Length = length,
            },
        };
        CfApi.CfExecute(ref opInfo, ref opParams);
    }
}
