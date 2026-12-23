using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>What the server deleted goes here too, read-only or not; what cannot go stays as it was.</summary>
public sealed class LocalDeleteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opencfdrive-delete-").FullName;

    public void Dispose()
    {
        foreach (var item in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(item, File.GetAttributes(item) & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(_root, recursive: true);
    }

    private string At(string path) => Path.Combine(_root, path);

    private string Make(string path, bool readOnly = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), "content");
        return readOnly ? Mark(path) : At(path);
    }

    private string Mark(string path)
    {
        File.SetAttributes(At(path), File.GetAttributes(At(path)) | FileAttributes.ReadOnly);
        return At(path);
    }

    private static bool IsReadOnly(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFile_Goes(bool readOnly)
    {
        var file = Make("file.txt", readOnly);
        LocalDelete.File(file);
        Assert.False(File.Exists(file));
        LocalDelete.File(file); // gone already
    }

    [Fact]
    public void AReadOnlyFileInUse_Stays_AndIsReadOnlyStill()
    {
        var file = Make("file.txt");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => LocalDelete.File(file));
        }

        Assert.True(IsReadOnly(file));
        Assert.Equal("content", File.ReadAllText(file));
    }

    /// <summary>As a git repository is: its files are read-only, and here a folder too.</summary>
    [Fact]
    public void AFolderWithReadOnlyFilesAndFolders_Goes()
    {
        Make(@"repo\objects\ab\cd");
        Make(@"repo\objects\ab\ef");
        Make(@"repo\readme.txt", readOnly: false);
        Mark(@"repo\objects\ab");
        Mark("repo");
        LocalDelete.Folder(At("repo"));
        Assert.False(Directory.Exists(At("repo")));
    }

    [Fact]
    public void WhereAFileIsInUse_TheRestOfTheFolderGoes_AndWhatStaysIsReadOnlyStill()
    {
        var open = Make(@"repo\objects\open");
        Make(@"repo\objects\other");
        Make(@"repo\objects\ab\cd");
        Mark(@"repo\objects");
        using (File.Open(open, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => LocalDelete.Folder(At("repo")));
        }

        Assert.Equal([At(@"repo\objects"), open], Directory.EnumerateFileSystemEntries(At("repo"), "*", SearchOption.AllDirectories));
        Assert.Equal((true, true), (IsReadOnly(open), IsReadOnly(At(@"repo\objects"))));
    }

    /// <summary>A file whose attributes may not be changed: only it stays, and the folders it is in.</summary>
    [Fact]
    public void WhereTheMarkOfAFileCannotBeCleared_TheRestOfTheFolderGoes()
    {
        var file = new FileInfo(Make(@"repo\objects\ab\kept"));
        Make(@"repo\objects\ab\other");
        Make(@"repo\objects\zz\last");
        Make(@"repo\readme.txt", readOnly: false);
        var refused = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteAttributes, AccessControlType.Deny);
        var access = file.GetAccessControl();
        access.AddAccessRule(refused);
        file.SetAccessControl(access);
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.SetAttributes(file.FullName, FileAttributes.Normal));
            Assert.ThrowsAny<Exception>(() => LocalDelete.Folder(At("repo")));
            Assert.Equal(
                [At(@"repo\objects"), At(@"repo\objects\ab"), file.FullName],
                Directory.EnumerateFileSystemEntries(At("repo"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            Assert.True(IsReadOnly(file.FullName));
        }
        finally
        {
            access.RemoveAccessRule(refused);
            file.SetAccessControl(access);
        }
    }

    /// <summary>What a link in the folder leads to is not in the folder: it stays, and as it is.</summary>
    [Fact]
    public void WhatALinkInTheFolderLeadsTo_IsLeftAlone()
    {
        var elsewhere = Make(@"elsewhere\file.txt");
        Make(@"repo\file.txt");
        using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{At(@"repo\link")}\" \"{At("elsewhere")}\"") { CreateNoWindow = true })!)
        {
            link.WaitForExit();
        }

        Assert.True(File.Exists(At(@"repo\link\file.txt")));
        using var watcher = new FileSystemWatcher(At("elsewhere")) { NotifyFilter = NotifyFilters.Attributes, EnableRaisingEvents = true };
        var touched = false;
        using var after = new ManualResetEventSlim();
        watcher.Changed += (_, e) =>
        {
            touched |= e.Name == "file.txt";
            if (e.Name == "after.txt")
            {
                after.Set();
            }
        };

        try
        {
            LocalDelete.Folder(At("repo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // .NET deletes the link, but says that it could not: it takes it
            // for a volume's mount point first, which it is not (and which is
            // an administrator's to remove).
            LocalDelete.Folder(At("repo"));
        }

        Assert.False(Directory.Exists(At("repo")));
        Make(@"elsewhere\after.txt");
        Assert.True(after.Wait(TimeSpan.FromSeconds(30)));
        Assert.False(touched, "The mark of a file outside the folder was cleared.");
        Assert.True(IsReadOnly(elsewhere));
    }

    [Fact]
    public void AnEmptyFolder_Goes_AndOneThatIsNotStaysAsItWas()
    {
        Directory.CreateDirectory(At("empty"));
        LocalDelete.EmptyFolder(Mark("empty"));
        Assert.False(Directory.Exists(At("empty")));

        Make(@"full\file.txt");
        Assert.ThrowsAny<IOException>(() => LocalDelete.EmptyFolder(Mark("full")));
        Assert.True(IsReadOnly(At("full")));
        Assert.True(File.Exists(At(@"full\file.txt")));
    }
}
