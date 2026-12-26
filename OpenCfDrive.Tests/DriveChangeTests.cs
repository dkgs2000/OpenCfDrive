using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// When the app may point the drive at another folder or remote: never where
/// the folder holds another remote's files, which would be deleted locally or
/// uploaded to the wrong place.
/// </summary>
public sealed class DriveChangeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-change", Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> _syncRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DriveState> _states = new(StringComparer.OrdinalIgnoreCase);

    private string Current => Path.Combine(_folder, "drive");

    public DriveChangeTests()
    {
        // The current drive: registered, and tracking box:'s files.
        Directory.CreateDirectory(Current);
        _syncRoots.Add(Current);
        _states[Current] = new DriveState("box:", 12);
    }

    private DriveChange Check(string newRoot, string newRemote) => CheckFrom(Current, "box:", newRoot, newRemote);

    /// <param name="root">The drive folder now, or null while no remote is chosen.</param>
    private DriveChange CheckFrom(string? root, string remote, string newRoot, string newRemote) =>
        DriveChange.Check(root, remote, newRoot, newRemote, IsSyncRoot, folder => _states.GetValueOrDefault(folder));

    /// <summary>As Windows has it: also what is in one, but not what is not there.</summary>
    private bool IsSyncRoot(string folder) =>
        Directory.Exists(folder) && _syncRoots.Any(root => LocalChanges.IsAtOrUnder(folder, root));

    [Fact]
    public void NothingChanges_IsAllowed_AndTouchesNothing()
    {
        var change = Check(Current + "\\", "box");

        Assert.True(change.Allowed);
        Assert.False(change.ChangesDrive);
    }

    [Fact]
    public void AnotherRemote_InTheSameFolder_IsRefused()
    {
        var change = Check(Current, "dropbox:");

        Assert.False(change.Allowed);
        Assert.Contains("new, empty drive folder", change.Problem);
    }

    [Fact]
    public void AnotherRemote_InTheSameFolder_IsAllowed_WhenTheDriveTracksNothing()
    {
        _states[Current] = new DriveState("e2e:", 0);

        var change = Check(Current, "dropbox:");

        Assert.True(change.Allowed);
        Assert.Null(change.OldSyncRootToUnregister);
        Assert.True(change.DiscardOldState);
    }

    [Fact]
    public void ANewFolder_MovesTheDrive_AndUnregistersTheOldOne()
    {
        var target = Path.Combine(_folder, "new");

        var change = Check(target, "box:");

        Assert.True(change.Allowed);
        Assert.Equal(Current, change.OldSyncRootToUnregister);
        Assert.Equal(target, change.NewSyncRoot);
        Assert.False(change.DiscardOldState);
    }

    [Fact]
    public void AnEmptyFolder_MayTakeAnotherRemote()
    {
        var target = Path.Combine(_folder, "empty");
        Directory.CreateDirectory(target);

        var change = Check(target, "dropbox:");

        Assert.True(change.Allowed);
        Assert.Equal(Current, change.OldSyncRootToUnregister);
    }

    [Fact]
    public void AFolderWithFiles_IsRefused()
    {
        var target = Path.Combine(_folder, "full");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "mine.txt"), "x");

        var change = Check(target, "box:");

        Assert.False(change.Allowed);
        Assert.Contains("not empty", change.Problem);
    }

    /// <summary>
    /// A folder the drive moved away from has a state from back then. With it,
    /// the files that stayed there and are no longer on the server would be
    /// deleted, and deletes that were never sent would be sent now. So it has
    /// to be empty, and starts anew.
    /// </summary>
    [Fact]
    public void TheFormerDriveOfThisRemote_HasToBeEmpty_AndStartsAnew()
    {
        var target = Path.Combine(_folder, "former");
        Directory.CreateDirectory(target);
        var kept = Path.Combine(target, "downloaded.txt");
        File.WriteAllText(kept, "x");
        _states[target] = new DriveState("box:", 3);

        Assert.False(Check(target, "box:").Allowed);

        File.Delete(kept);
        Assert.True(Check(target, "box:") is { Allowed: true, DiscardOldState: true });
    }

    /// <summary>
    /// The settings were lost: no remote is chosen, but Windows still has the
    /// folder as this remote's drive. It goes on with what it knows, as if
    /// nothing had happened; for another remote it is not empty.
    /// </summary>
    [Fact]
    public void WithoutSettings_ARegisteredDrive_GoesOnWithItsState()
    {
        var change = CheckFrom(null, "e2e:", Current, "box:");

        Assert.True(change.Allowed);
        Assert.False(change.ChangesDrive);
        Assert.False(CheckFrom(null, "e2e:", Current, "dropbox:").Allowed);
    }

    /// <summary>
    /// While no remote is chosen there is no drive to move: the default folder,
    /// which the settings then stand for, may be another drive's after all.
    /// </summary>
    [Fact]
    public void WithoutARemote_SettingOneUp_IsNoMove()
    {
        var change = CheckFrom(null, "e2e:", Path.Combine(_folder, "new"), "nas:");

        Assert.True(change.Allowed);
        Assert.Null(change.OldSyncRootToUnregister);
        Assert.False(change.ChangesDrive);
    }

    /// <summary>
    /// The settings name another remote than the folder's (edited by hand), so
    /// the service refuses it. The folder may go back to its own, not to a third.
    /// </summary>
    [Fact]
    public void TheFoldersOwnRemote_MayBeChosenAgain()
    {
        var change = CheckFrom(Current, "nas:", Current, "box:");

        Assert.True(change.Allowed);
        Assert.False(change.ChangesDrive);

        var third = CheckFrom(Current, "nas:", Current, "dropbox:");
        Assert.False(third.Allowed);
        Assert.Contains("already the drive for box:", third.Problem);
    }

    [Fact]
    public void TheFormerDriveOfAnotherRemote_IsRefused()
    {
        var target = Path.Combine(_folder, "former");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "downloaded.txt"), "x");
        _states[target] = new DriveState("dropbox:", 3);

        Assert.False(Check(target, "box:").Allowed);
    }

    [Fact]
    public void AnEmptyFolderWithOldState_DiscardsThatState()
    {
        var target = Path.Combine(_folder, "emptied");
        Directory.CreateDirectory(target);
        _states[target] = new DriveState("dropbox:", 3);

        var change = Check(target, "box:");

        Assert.True(change.Allowed);
        Assert.True(change.DiscardOldState);
    }

    /// <summary>
    /// A damaged database: whose it is, is not known. An emptied folder starts
    /// with a new one, and the drive it belongs to does not take another remote.
    /// </summary>
    [Fact]
    public void ADamagedDatabase_IsReplacedForAnEmptyFolder_AndNoOtherRemotesDrive()
    {
        var target = Path.Combine(_folder, "emptied");
        Directory.CreateDirectory(target);
        var database = Path.Combine(_folder, "damaged.db");
        File.WriteAllText(database, "this is no database, but it is long enough to have been one");
        _states[target] = _states[Current] = DriveChange.StateIn(database)!;

        Assert.True(Check(target, "box:") is { Allowed: true, DiscardOldState: true });
        Assert.False(Check(Current, "dropbox:").Allowed);

        SqliteMetadataStore.Delete(database);
        Assert.Null(DriveChange.StateIn(database));
    }

    /// <summary>
    /// No drive goes into a synced folder, its own or OneDrive's, whether the
    /// folder is there or would be made, empty or not. A folder of the drive's
    /// own would be sent once more, to the top of the remote; in OneDrive's,
    /// the new drive could not start once the old one is gone.
    /// </summary>
    [Fact]
    public void AFolderInASyncedOne_IsRefused()
    {
        var oneDrive = Path.Combine(_folder, "OneDrive");
        _syncRoots.Add(oneDrive);
        var full = Path.Combine(Current, "work");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "downloaded.txt"), "x");
        Directory.CreateDirectory(Path.Combine(oneDrive, "empty"));

        // One that was this remote's drive once, before the folder above it was.
        var former = Path.Combine(oneDrive, "former");
        Directory.CreateDirectory(former);
        _states[former] = new DriveState("box:", 3);

        foreach (var folder in new[] { full, Path.Combine(oneDrive, "empty"), Path.Combine(oneDrive, "new", "drive"), former })
        {
            var change = Check(folder, "box:");
            Assert.False(change.Allowed);
            Assert.Contains("synced already", change.Problem);
        }
    }

    /// <summary>
    /// The disk of a folder is not there: the folder may be full, and another
    /// remote's drive. Only moving away from it is possible.
    /// </summary>
    [Fact]
    public void AFolderOnADiskThatIsNotThere_IsRefused()
    {
        var disk = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => $@"{(char)letter}:\").Last(root => !Directory.Exists(root));
        var unplugged = Path.Combine(disk, "drive");
        _states[unplugged] = new DriveState("box:", 12);

        foreach (var change in new[] { CheckFrom(unplugged, "box:", unplugged, "nas:"), Check(unplugged, "box:") })
        {
            Assert.False(change.Allowed);
            Assert.Contains("disk", change.Problem);
        }

        Assert.True(CheckFrom(unplugged, "box:", Path.Combine(_folder, "new"), "box:").Allowed);
    }

    [Fact]
    public void ARegisteredFolder_IsNeverListed()
    {
        // Another drive that tracks files: refused from its state alone,
        // without listing it (that would ask its provider to fill it).
        var other = Path.Combine(_folder, "other-drive");
        Directory.CreateDirectory(other);
        _syncRoots.Add(other);
        _states[other] = new DriveState("dropbox:", 5);

        Assert.False(Check(other, "box:").Allowed);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
