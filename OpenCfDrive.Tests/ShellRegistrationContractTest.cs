using System.Diagnostics;
using Microsoft.Win32;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Pins the Explorer (shell) registration done through
/// StorageProviderSyncRootManager against the real platform: the root shows
/// up as a storage provider with our id, name and pinning support, it can be
/// re-registered (upgrade) and unregistered, and a root registered by an
/// earlier version through CfRegisterSyncRoot alone can be upgraded in place.
/// </summary>
public class ShellRegistrationContractTest(ITestOutputHelper output)
{
    [SkippableFact]
    public void Register_AddsTheRootToExplorer_AndUnregisterRemovesIt()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        var registrar = new SyncRootRegistrar();
        var id = SyncRootRegistrar.ShellSyncRootId(syncRoot);

        try
        {
            var first = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            output.WriteLine(first.Message);
            Assert.True(first.Success, first.Message);
            Assert.True(first.ShellIntegrated, first.Message);

            // What Explorer reads: name, icon, the navigation pane CLSID, and
            // which folder belongs to this user.
            using (var key = Registry.LocalMachine.OpenSubKey($@"{SyncRootRegistrar.ShellRegistryKey}\{id}"))
            {
                Assert.NotNull(key);
                Assert.Equal("OpenCfDrive - drive", key.GetValue("DisplayNameResource"));
                Assert.NotNull(key.GetValue("IconResource"));
                Assert.NotNull(key.GetValue("NamespaceCLSID"));
                output.WriteLine($"Flags=0x{key.GetValue("Flags"):X}");

                using var users = key.OpenSubKey("UserSyncRoots");
                Assert.NotNull(users);
                Assert.Contains(users.GetValueNames(), n => string.Equals(
                    users.GetValue(n) as string, Path.GetFullPath(syncRoot), StringComparison.OrdinalIgnoreCase));
            }

            Assert.True(IsSyncRoot(syncRoot), "The folder is not a Cloud Files sync root.");

            // A restart/upgrade registers the same id again.
            var again = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(again.ShellIntegrated, again.Message);

            var removed = registrar.Unregister(syncRoot);
            output.WriteLine(removed.Message);
            Assert.True(removed.Success, removed.Message);
            Assert.True(removed.ShellIntegrated, removed.Message);
            Assert.False(SyncRootRegistrar.IsShellRegistered(id), "The Explorer entry is still there after unregistering.");
            Assert.False(IsSyncRoot(syncRoot), "The driver registration is still there after unregistering.");
        }
        finally
        {
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// A new name takes effect by registering again, as the service does at
    /// every start: the navigation pane entry keeps its CLSID and takes the
    /// name, so the drive is renamed without being removed. Without a name,
    /// or with one Windows refuses, it gets the default again.
    /// </summary>
    [SkippableFact]
    public void RegisterAgain_WithAnotherName_RenamesTheEntryInPlace()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        var registrar = new SyncRootRegistrar();
        var id = SyncRootRegistrar.ShellSyncRootId(syncRoot);

        try
        {
            var first = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid(), "Work");
            output.WriteLine(first.Message);
            Assert.True(first.ShellIntegrated, first.Message);
            var (clsid, name, entryName) = Names(id);
            Assert.Equal(("Work", "Work"), (name, entryName));

            var renames = new (string? Chosen, string Expected)[]
            {
                ("Photos and work", "Photos and work"),
                (null, "OpenCfDrive - drive"),
                ("@work", "OpenCfDrive - drive"),
            };
            foreach (var (chosen, expected) in renames)
            {
                var again = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid(), chosen);
                output.WriteLine(again.Message);
                Assert.True(again.ShellIntegrated, again.Message);
                Assert.Equal((clsid, expected, expected), Names(id));
            }
        }
        finally
        {
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// The entry's navigation pane CLSID, the name Explorer's registration
    /// holds, and the name of the navigation pane entry (the CLSID's own).
    /// </summary>
    private static (string Clsid, string? Name, string? EntryName) Names(string id)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{SyncRootRegistrar.ShellRegistryKey}\{id}");
        Assert.NotNull(key);
        var clsid = Assert.IsType<string>(SyncRootRegistrar.NavigationPaneClsid(id));
        using var entry = Registry.CurrentUser.OpenSubKey($@"Software\Classes\CLSID\{clsid}");
        Assert.NotNull(entry);
        return (clsid, key.GetValue("DisplayNameResource") as string, entry.GetValue(null) as string);
    }

    [SkippableFact]
    public void Register_UpgradesARootRegisteredByAnEarlierVersion()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        Directory.CreateDirectory(syncRoot);
        var registrar = new SyncRootRegistrar();

        try
        {
            var old = registrar.RegisterWithDriverOnly(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(old.Success, old.Message);
            Assert.False(SyncRootRegistrar.IsShellRegistered(SyncRootRegistrar.ShellSyncRootId(syncRoot)));

            var upgraded = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            output.WriteLine(upgraded.Message);
            Assert.True(upgraded.ShellIntegrated, upgraded.Message);
            Assert.True(SyncRootRegistrar.IsShellRegistered(SyncRootRegistrar.ShellSyncRootId(syncRoot)));
        }
        finally
        {
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// Windows refuses a drive (here one inside another that nothing is
    /// connected to): the start fails and says why, and the folder and what is
    /// in it stay as they are.
    /// </summary>
    [SkippableFact]
    public async Task ADriveWindowsRefuses_FailsToStart_AndItsFolderIsLeftAlone()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var outer = Path.Combine(root, "drive");
        var inner = Path.Combine(outer, "inner");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(inner, "f.txt"), "mine");
        var registrar = new SyncRootRegistrar();
        try
        {
            Assert.True(registrar.Register(outer, Guid.NewGuid(), Guid.NewGuid()).Success);

            var engine = new CloudSyncEngine(inner, "none:", new RcloneEndpoint("http://127.0.0.1:1"), Path.Combine(root, "state.db"), output.WriteLine);
            await using (engine)
            {
                var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.InitializeAsync());
                output.WriteLine(refused.Message);
                Assert.Contains("Windows refused to register", refused.Message);
            }

            Assert.False(SyncRootRegistrar.IsShellRegistered(SyncRootRegistrar.ShellSyncRootId(inner)));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(inner, "f.txt")));
            Assert.False(new CloudPlaceholderService().QueryState(Path.Combine(inner, "f.txt")).IsPlaceholder);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            registrar.Unregister(inner); // should a Windows take it after all
            registrar.Unregister(outer);
            TryDelete(root);
        }
    }

    /// <summary>
    /// A drive whose folder was deleted leaves its Explorer entry behind: a
    /// folder made there again would count as the drive it was. Unregistering
    /// removes it, with no folder there.
    /// </summary>
    [SkippableFact]
    public void ADeletedFolder_IsStillRegistered_AndCanBeUnregistered()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        var registrar = new SyncRootRegistrar();
        try
        {
            Assert.False(SyncRootRegistrar.IsRegistered(syncRoot));
            var inside = Directory.CreateDirectory(Path.Combine(syncRoot, "inside")).FullName;
            var registered = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(registered.ShellIntegrated, registered.Message);
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot));

            // A folder in it is in a sync root, but has nothing of its own.
            Assert.True(SyncRootRegistrar.IsSyncRoot(inside));
            Assert.False(SyncRootRegistrar.IsRegistered(inside));

            Directory.Delete(syncRoot, recursive: true);
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot));
            Assert.False(SyncRootRegistrar.IsSyncRoot(syncRoot));

            var removed = registrar.Unregister(syncRoot);
            output.WriteLine(removed.Message);
            Assert.True(removed.Success, removed.Message);
            Directory.CreateDirectory(syncRoot);
            Assert.False(SyncRootRegistrar.IsRegistered(syncRoot));
        }
        finally
        {
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// The settings, edited by hand, may name OneDrive's folder, or another
    /// program may have the folder of a drive that was deleted, whose Explorer
    /// entry stayed. Unregistering leaves it as it is, with what is only
    /// online in it: what goes from there, OneDrive deletes on its server.
    /// </summary>
    [SkippableFact]
    public void AnotherProgramsFolder_IsLeftAsItIs()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Directory.CreateDirectory(Path.Combine(root, "theirs")).FullName;
        var registrar = new SyncRootRegistrar();
        try
        {
            // Ours, whatever its name is.
            var ours = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid(), "Photos");
            Assert.True(ours.Success, ours.Message);
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot));

            // Only the entry is left of it, and that is still ours to remove.
            Assert.True(CfApi.Succeeded(CfApi.CfUnregisterSyncRoot(syncRoot)));
            Assert.True(SyncRootRegistrar.IsShellRegistered(SyncRootRegistrar.ShellSyncRootId(syncRoot)));
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot));

            var registered = registrar.RegisterWithDriverOnly(syncRoot, Guid.NewGuid(), Guid.NewGuid(), "Another program");
            Assert.True(registered.Success, registered.Message);
            Placeholders.Create(syncRoot, new RcloneItemMetadata("f.txt", "f.txt", 5, DateTimeOffset.UtcNow, IsDirectory: false));

            Assert.True(SyncRootRegistrar.IsSyncRoot(syncRoot));
            Assert.False(SyncRootRegistrar.IsRegistered(syncRoot));
            var refused = registrar.Unregister(syncRoot);
            output.WriteLine(refused.Message);
            Assert.False(refused.Success);
            Assert.True(IsSyncRoot(syncRoot));
            Assert.True(File.Exists(Path.Combine(syncRoot, "f.txt")));

            // The other program gone, it can be removed. Without an entry, ours is what we registered.
            Assert.True(CfApi.Succeeded(CfApi.CfUnregisterSyncRoot(syncRoot)));
            var removed = registrar.Unregister(syncRoot);
            Assert.True(removed.Success, removed.Message);
            Assert.False(SyncRootRegistrar.IsRegistered(syncRoot));
            Assert.True(registrar.RegisterWithDriverOnly(syncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot));
            Assert.True(SyncRootRegistrar.IsRegistered(syncRoot + "\\"));
        }
        finally
        {
            CfApi.CfUnregisterSyncRoot(syncRoot);
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// A link in the drive may lead to another drive, whose service would take
    /// the files that go from there for files the user deleted.
    /// </summary>
    [SkippableFact]
    public void Unregister_LeavesAlone_WhatALinkLeadsTo()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        var link = Path.Combine(syncRoot, "link");
        var registrar = new SyncRootRegistrar();

        // Both look like files that are only online.
        var elsewhere = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName, "theirs.txt");
        var inside = Path.Combine(Directory.CreateDirectory(Path.Combine(syncRoot, "folder")).FullName, "ours.txt");
        foreach (var file in new[] { elsewhere, inside })
        {
            File.WriteAllText(file, "content");
            File.SetAttributes(file, FileAttributes.Offline);
        }

        try
        {
            using (var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/j", link, Path.GetDirectoryName(elsewhere)!]) { CreateNoWindow = true })!)
            {
                made.WaitForExit();
                Assert.Equal(0, made.ExitCode);
            }

            var registered = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(registered.Success, registered.Message);
            var removed = registrar.Unregister(syncRoot);
            output.WriteLine(removed.Message);
            Assert.True(removed.Success, removed.Message);
            Assert.False(File.Exists(inside)); // it does look into the drive's own folders
            Assert.True(File.Exists(elsewhere));
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link); // the link, not what it leads to
            }

            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    /// <summary>
    /// Asks the Cloud Files driver directly. Placeholder attributes are not
    /// usable here: Windows masks them for processes outside the system
    /// directories (see docs/architecture.md, placeholder compatibility mode).
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unregister_RemovesPlaceholders_SoTheFolderCanBeDeleted(bool orphanedFirst)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-shell", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        var registrar = new SyncRootRegistrar();

        try
        {
            var registered = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
            output.WriteLine(registered.Message);
            Assert.True(registered.ShellIntegrated, registered.Message);

            // Unregistering then runs with no provider, as on uninstall.
            Placeholders.Create(
                syncRoot,
                new RcloneItemMetadata("d/", "d", 0, DateTimeOffset.UtcNow, IsDirectory: true),
                new RcloneItemMetadata("d/g.txt", "d/g.txt", 5, DateTimeOffset.UtcNow, IsDirectory: false),
                new RcloneItemMetadata("f.txt", "f.txt", 5, DateTimeOffset.UtcNow, IsDirectory: false));

            if (orphanedFirst)
            {
                // What an earlier version did: shell unregister only, which
                // leaves orphaned placeholders that cannot even be deleted.
                Windows.Storage.Provider.StorageProviderSyncRootManager.Unregister(SyncRootRegistrar.ShellSyncRootId(syncRoot));
                Assert.False(IsSyncRoot(syncRoot));
            }

            var removed = registrar.Unregister(syncRoot);
            output.WriteLine(removed.Message);

            Assert.False(IsSyncRoot(syncRoot));
            Assert.False(SyncRootRegistrar.IsShellRegistered(SyncRootRegistrar.ShellSyncRootId(syncRoot)));
            Directory.Delete(syncRoot, recursive: true);
            Assert.False(Directory.Exists(syncRoot));
        }
        finally
        {
            registrar.Unregister(syncRoot);
            TryDelete(root);
        }
    }

    private static bool IsSyncRoot(string path) =>
        CfApi.Succeeded(CfApi.CfGetSyncRootInfoByPath(path, 0, out _, sizeof(long), out _));

    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // ignored
        }
    }
}
