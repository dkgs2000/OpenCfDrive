using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// When Explorer is told to look at a folder's sync state again: once, when
/// the last item sent from it is done.
/// </summary>
public sealed class FoldersUnderWayTests
{
    private readonly List<string> _told = [];
    private readonly FoldersUnderWay _underWay;

    public FoldersUnderWayTests() => _underWay = new FoldersUnderWay(_told.Add);

    [Fact]
    public void AFolder_IsToldOnce_WhenTheLastOfItsItemsIsDone()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\a\2.txt");

        _underWay.Done(@"C:\drive\a\1.txt");
        Assert.Empty(_told);

        _underWay.Done(@"C:\drive\a\2.txt");
        Assert.Equal([@"C:\drive\a"], _told);
    }

    [Fact]
    public void EachFolder_IsToldForItsOwnItemsOnly()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\a\deep\2.txt");
        _underWay.Add(@"C:\drive\b\3.txt");

        _underWay.Done(@"C:\drive\a\deep\2.txt");
        Assert.Equal([@"C:\drive\a\deep"], _told);

        _underWay.Done(@"C:\drive\a\1.txt");
        Assert.Equal([@"C:\drive\a\deep", @"C:\drive\a"], _told);
    }

    /// <summary>A file renamed and then uploaded, or a new folder found twice, is in two steps of the run.</summary>
    [Fact]
    public void AnItemInTwoSteps_IsDoneAfterTheSecond()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\A\1.TXT");

        _underWay.Done(@"C:\drive\a\1.txt");
        Assert.Empty(_told);

        _underWay.Done(@"C:\drive\a\1.txt");
        Assert.Equal([@"C:\drive\a"], _told);
    }

    /// <summary>The run also looks at files that turn out to have nothing to send.</summary>
    [Fact]
    public void AnItemNotAdded_SaysNothing()
    {
        _underWay.Add(@"C:\drive\a\1.txt");

        _underWay.Done(@"C:\drive\a\other.txt");
        _underWay.Done(@"C:\drive\b\other.txt");
        Assert.Empty(_told);
    }
}
