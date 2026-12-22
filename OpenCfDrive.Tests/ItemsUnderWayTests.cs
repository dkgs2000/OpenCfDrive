using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// When Explorer is told to look at sync states again: at each item once it is
/// done, and at the folder it is in once, when the last of its items is.
/// </summary>
public sealed class ItemsUnderWayTests
{
    private readonly List<string> _told = [];
    private readonly ItemsUnderWay _underWay;

    public ItemsUnderWayTests() => _underWay = new ItemsUnderWay(_told.Add);

    [Fact]
    public void AnItem_IsToldWhenDone_AndItsFolderOnce_AfterTheLast()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\a\2.txt");

        Assert.False(_underWay.Done(@"C:\drive\a\1.txt"));
        Assert.Equal([@"C:\drive\a\1.txt"], _told);

        Assert.True(_underWay.Done(@"C:\drive\a\2.txt"));
        Assert.Equal([@"C:\drive\a\1.txt", @"C:\drive\a\2.txt", @"C:\drive\a"], _told);
    }

    [Fact]
    public void EachFolder_IsToldForItsOwnItemsOnly()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\a\deep\2.txt");
        _underWay.Add(@"C:\drive\b\3.txt");

        _underWay.Done(@"C:\drive\a\deep\2.txt");
        Assert.Equal([@"C:\drive\a\deep\2.txt", @"C:\drive\a\deep"], _told);

        _told.Clear();
        _underWay.Done(@"C:\drive\a\1.txt");
        Assert.Equal([@"C:\drive\a\1.txt", @"C:\drive\a"], _told);
    }

    /// <summary>A file renamed and then uploaded, or a new folder found twice, is in two steps of the run.</summary>
    [Fact]
    public void AnItemInTwoSteps_IsDoneAfterTheSecond()
    {
        _underWay.Add(@"C:\drive\a\1.txt");
        _underWay.Add(@"C:\drive\A\1.TXT");

        Assert.False(_underWay.Done(@"C:\drive\a\1.txt"));
        Assert.Empty(_told);

        Assert.True(_underWay.Done(@"C:\drive\a\1.txt"));
        Assert.Equal([@"C:\drive\a\1.txt", @"C:\drive\a"], _told);
    }

    /// <summary>The run also looks at files that turn out to have nothing to send.</summary>
    [Fact]
    public void AnItemNotAdded_SaysNothing()
    {
        _underWay.Add(@"C:\drive\a\1.txt");

        Assert.False(_underWay.Done(@"C:\drive\a\other.txt"));
        Assert.False(_underWay.Done(@"C:\drive\b\other.txt"));
        Assert.Empty(_told);
    }
}
