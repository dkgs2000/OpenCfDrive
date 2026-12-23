using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>For tests with folders held by <see cref="FolderReads"/>.</summary>
internal static class Holding
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Follows these folders, and no others, until all are held.</summary>
    public static void FollowUntilHeld(this FolderReads reads, ManualTime time, params string[] folders)
    {
        reads.Follow(folders);
        reads.UntilHeld(time, folders);
    }

    /// <summary>
    /// Until these folders, which it follows, are all held. That may be a while
    /// later (on the test's clock): after a change in any folder none is taken
    /// at once, and what a program did before may be told only now.
    /// </summary>
    public static void UntilHeld(this FolderReads reads, ManualTime time, params string[] folders)
    {
        var clock = Stopwatch.StartNew();
        bool held;
        while (!(held = folders.All(reads.IsHeld)) && clock.Elapsed < Timeout)
        {
            Assert.True(time.Scheduled(0).Wait(Timeout), "No folder is to be taken again.");
            time.Pass(FolderReads.AfterAChange);
            time.Fire();
        }

        Assert.True(held, $"Not all are held: {string.Join(", ", folders)}");
    }
}
