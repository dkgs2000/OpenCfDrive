using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// What failed and is tried again by itself, where no file here can be marked
/// for it: the icon and the app's list show it until its folder was looked at
/// again without it. The clock is set by hand.
/// </summary>
public sealed class OpenProblemsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ocd-problems-").FullName;
    private readonly Clock _clock = new();
    private readonly OpenProblems _problems;
    private int _changes;
    private int _looks;

    public OpenProblemsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs", "work"));
        _problems = new OpenProblems(LocalPathOf, _clock);
        _problems.Changed += () => _changes++;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string LocalPathOf(string path)
    {
        _looks++;
        return Path.Combine(_root, path.Replace('/', '\\'));
    }

    private string[] Paths() => _problems.Items().Select(item => item.Path).ToArray();

    private DateTimeOffset Later()
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        return _clock.GetUtcNow();
    }

    [Fact]
    public void AFolderThatCouldNotBeListed_IsOver_OnlyOnceItWasItself()
    {
        _problems.NotListed("docs/work", "500 Internal Server Error");

        _problems.Looked("docs", Later()); // the folder it is in: says nothing about what is in this one
        _problems.Looked("", Later());
        Assert.Equal(["docs/work"], Paths());

        _problems.Looked("Docs/Work", Later());
        Assert.Empty(Paths());
        Assert.Equal(2, _changes);
    }

    [Fact]
    public void AnItemThatCouldNotBeTaken_IsOver_OnceItsFolderWasLookedAtWithoutIt()
    {
        _problems.NotTaken("docs/a.txt", "in use");
        _problems.NotTaken("docs/work/b.txt", "in use");

        // It failed during this look itself, and again after it began.
        var began = Later();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _problems.NotTaken("docs/a.txt", "in use");
        _problems.Looked("docs", began);
        Assert.Equal(["docs/a.txt", "docs/work/b.txt"], Paths().Order());

        _problems.Looked("docs", Later());
        Assert.Equal(["docs/work/b.txt"], Paths());

        _problems.Taken("docs/work/B.txt");
        Assert.Empty(Paths());
    }

    /// <summary>The list is newest first: what goes on failing the same way does not jump to the top at each try.</summary>
    [Fact]
    public void WhatFailsAgain_KeepsItsTime_UnlessItFailsForAnotherReason()
    {
        _problems.NotListed("docs", "500");
        var first = Assert.Single(_problems.Items()).Time;

        Later();
        _problems.NotListed("docs", "500");
        Assert.Equal(first, Assert.Single(_problems.Items()).Time);
        Assert.Equal(1, _changes);

        var later = Later();
        _problems.NotListed("docs", "timeout");
        var item = Assert.Single(_problems.Items());
        Assert.Equal((later, "timeout"), (item.Time, item.Problem));
        Assert.Equal(1, _changes);
    }

    [Fact]
    public void WhatIsInAFolderThatIsGoneHere_IsNoProblemAnyMore()
    {
        _problems.NotListed("docs/work", "500");
        _problems.NotTaken("docs/work/b.txt", "in use");
        _problems.NotTaken("docs/a.txt", "in use");

        Later();
        _problems.ForgetGone();
        Assert.Equal(3, Paths().Length);

        Directory.Delete(Path.Combine(_root, "docs", "work"));
        _problems.ForgetGone();
        Assert.Equal(["docs/a.txt"], Paths());
        Assert.Equal(4, _changes); // told: the icon goes by it
    }

    /// <summary>The app waits two seconds for a status, which has the list twice: thousands must not each ask the disk.</summary>
    [Fact]
    public void ManyProblems_AreListedWithoutAskingTheDisk()
    {
        for (var i = 0; i < 5_000; i++)
        {
            _problems.NotTaken($"docs/log 10:{i}.txt", "Windows can't use its name");
        }

        Assert.Equal(5_000, _problems.Items().Count);
        Assert.Equal(0, _looks);

        Later();
        _problems.ForgetGone();
        Assert.Equal(1, _looks); // once for the folder they are all in
        Assert.Equal(5_000, _problems.Items().Count);
    }

    [Fact]
    public void AProblemOfTheWholeDrive_StaysUntilThatWentWell()
    {
        _problems.OfDrive("run", "the disk is full");
        _problems.OfDrive("look", "500");

        _problems.Looked("", Later());
        Assert.Equal(["", ""], Paths());

        _problems.OfDrive("run", null);
        Assert.Equal("500", Assert.Single(_problems.Items()).Problem);
        _problems.OfDrive("look", null);
        _problems.OfDrive("look", null);
        Assert.Empty(Paths());
        Assert.Equal(4, _changes);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan time) => _now += time;
    }
}
