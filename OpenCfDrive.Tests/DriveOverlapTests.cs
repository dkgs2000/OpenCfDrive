using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>Which drives can't be beside each other: moving a file from one to the other would delete it.</summary>
public sealed class DriveOverlapTests
{
    private static EffectiveSettings Drive(string folder, string? remote, string? name = null) =>
        DriveSettingsFile.Resolve(new DriveSettings { SyncRoot = folder, Remote = remote, DriveName = name }, _ => null);

    [Theory]
    [InlineData("nas:", "nas:", "nas: is the remote of the drive 'Photos' already.")]
    [InlineData("NAS", "nas:", "NAS: is the remote of the drive 'Photos' already.")]
    [InlineData("nas:photos", "nas:", "nas:photos is inside nas:, the remote of the drive 'Photos'.")]
    [InlineData("nas:", "nas:photos", "nas:photos, the remote of the drive 'Photos', is inside nas:.")]
    [InlineData("nas:/Photos/2024/", "nas:photos", "nas:Photos/2024 is inside nas:photos, the remote of the drive 'Photos'.")]
    [InlineData("nas,timeout=5s:photos", "nas:", "nas,timeout=5s:photos is inside nas:, the remote of the drive 'Photos'.")]
    [InlineData("nas:photos", "nas:music", null)]
    [InlineData("nas:photos", "nas:photos-old", null)]
    [InlineData("nas:", "nas2:", null)]
    [InlineData("nas:", null, null)] // no remote chosen: no drive yet
    public void Remotes(string mine, string? its, string? problem) =>
        AssertSays(problem, DriveOverlap.Find(Drive(@"D:\Mine", mine), [Drive(@"D:\Other", "other:"), Drive(@"D:\Its", its, "Photos")]));

    [Theory]
    [InlineData(@"D:\Photos", @"d:\photos\", @"'D:\Photos' is the folder of the drive 'Photos' already.")]
    [InlineData(@"D:\Photos\Work", @"D:\Photos", @"'D:\Photos\Work' is inside 'D:\Photos', the folder of the drive 'Photos'.")]
    [InlineData(@"D:\", @"D:\Photos", @"'D:\Photos', the folder of the drive 'Photos', is inside 'D:\'.")]
    [InlineData(@"D:\Photos2", @"D:\Photos", null)]
    [InlineData(@"E:\Photos", @"D:\Photos", null)]
    public void Folders(string mine, string its, string? problem) =>
        AssertSays(problem, DriveOverlap.Find(Drive(mine, "nas:"), [Drive(its, "box:", "Photos")]));

    private static void AssertSays(string? problem, string? said)
    {
        if (problem is null)
        {
            Assert.Null(said);
        }
        else
        {
            Assert.StartsWith(problem + " Two drives can't share files", said);
        }
    }
}
