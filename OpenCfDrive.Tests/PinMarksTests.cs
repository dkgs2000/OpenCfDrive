using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>Which mark of a folder is a request: one it did not have when it was last seen, also before a restart, or that was not acted on yet.</summary>
public sealed class PinMarksTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("opencfdrive-marks-").FullName;
    private readonly SqliteMetadataStore _store;

    public PinMarksTests()
    {
        _store = new SqliteMetadataStore(Path.Combine(_folder, "state.db"));
        _store.Initialize();
        Row("docs/");
        Row("docs/sub/");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private void Row(string remotePath) =>
        _store.UpsertFile(remotePath, Local(remotePath), remotePath, 0, isPlaceholder: true, isDirectory: true, 0, null);

    private string Local(string remotePath) => Path.Combine(_folder, "drive", remotePath.TrimEnd('/').Replace('/', '\\'));

    /// <summary>Makes the folder on the disk, with this mark.</summary>
    private string Make(string remotePath, PinMark mark)
    {
        var folder = Directory.CreateDirectory(Local(remotePath));
        folder.Attributes |= mark == PinMark.Free ? CloudSyncEngine.UnpinnedAttribute : 0;
        return folder.FullName;
    }

    /// <summary>A request that is acted on.</summary>
    private static bool Acted(PinMarks marks, string folder, PinMark mark)
    {
        var request = marks.Changed(folder, mark);
        marks.ActedOn(folder, mark);
        return request;
    }

    [Fact]
    public void AMark_IsNewOnce_AndNotAfterARestart()
    {
        var marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.None));
        Assert.True(Acted(marks, Local("docs/"), PinMark.Keep));
        Assert.False(marks.Changed(Local("DOCS/"), PinMark.Keep));

        marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.Keep));
        Assert.True(Acted(marks, Local("docs/"), PinMark.Free));
        Assert.True(marks.Changed(Local("docs/"), PinMark.None));

        marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.None));
        Assert.True(marks.Changed(Local("docs/"), PinMark.Free));
    }

    /// <summary>The service stopped before the request was through: it is one again, as is the mark from before it.</summary>
    [Theory]
    [InlineData(PinMark.Free)]
    [InlineData(PinMark.Keep)]
    public void AMarkThatWasNotActedOn_IsNewAfterARestart(PinMark then)
    {
        var marks = new PinMarks(_store);
        Acted(marks, Local("docs/"), PinMark.Keep);
        Assert.True(marks.Changed(Local("docs/"), PinMark.Free));
        Assert.False(marks.Changed(Local("docs/"), PinMark.Free)); // under way
        marks.ActedOn(Local("docs/"), PinMark.Keep); // the one before, through only now

        marks = new PinMarks(_store);
        Assert.True(marks.Changed(Local("docs/"), then));
    }

    /// <summary>A listing writes the folder's row again; a rename takes it along.</summary>
    [Fact]
    public void AMark_StaysWithTheFoldersRow()
    {
        Acted(new PinMarks(_store), Local("docs/sub/"), PinMark.Free);
        Row("docs/sub/");
        _store.RenameTree("docs/", "papers/", Local("papers/"));
        var marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("papers/sub/"), PinMark.Free));
        Assert.True(marks.Changed(Local("docs/sub/"), PinMark.Free));
    }

    /// <summary>Before the server has the rename, and also where Windows refuses it.</summary>
    [Fact]
    public void ARenamedFolder_AndThoseInIt_AreNotMarkedAnew()
    {
        var marks = new PinMarks(_store);
        Acted(marks, Local("docs/"), PinMark.Free);
        Acted(marks, Local("docs/sub/"), PinMark.Keep);
        marks.Renamed(Local("docs/"), Local("papers/"));
        Assert.False(marks.Changed(Local("papers/"), PinMark.Free));
        Assert.False(marks.Changed(Local("papers/sub/"), PinMark.Keep));
        Assert.False(marks.Changed(Local("docs/"), PinMark.Free));
        Assert.True(marks.Changed(Local("docsx/"), PinMark.Free));
    }

    /// <summary>
    /// Renamed or moved before its mark was acted on (or even seen, if
    /// <paramref name="seen"/> is false): what is left of it is not found under
    /// the old names, and it is a request under the new ones. Also in a folder
    /// with the same mark, which it did not get from that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderRenamedBeforeItsMarkWasActedOn_IsStillToBe(bool seen)
    {
        var marks = new PinMarks(_store);
        var docs = Make("docs/", PinMark.Free);
        var moved = Path.Combine(Make("freed/", PinMark.Free), "docs");
        if (seen)
        {
            Assert.True(marks.Changed(docs, PinMark.Free));
        }

        marks.Renamed(docs, moved);
        Directory.Move(docs, moved);
        marks.Came(moved, inFolder: true);
        marks.ActedOn(docs, PinMark.Free);
        Assert.True(marks.Changed(moved, PinMark.Free));
        Assert.True(marks.Changed(docs, PinMark.Free));
    }

    /// <summary>It was marked before it is seen that it was made: the folder it is in has no mark, or another.</summary>
    [Fact]
    public void AFolderMarkedAsSoonAsItIsMade_IsActedOn()
    {
        var marks = new PinMarks(_store);
        Make("docs/", PinMark.None);
        var made = Make("docs/new/", PinMark.Free);
        marks.Came(made, inFolder: true);
        Assert.True(marks.Changed(made, PinMark.Free));
    }

    /// <summary>A new folder with the mark of the one it is in. It has no row until the server has it: kept then.</summary>
    [Fact]
    public void AFolderMadeWithAMark_IsNotMarkedAnew_NorAfterARestart()
    {
        var marks = new PinMarks(_store);
        Make("docs/", PinMark.Free);
        var made = Make("docs/new/", PinMark.Free);
        marks.Came(made, inFolder: true);
        Assert.False(marks.Changed(made, PinMark.Free));
        marks.KeepTheRest();
        Row("docs/new/");
        marks.KeepTheRest();
        Assert.False(new PinMarks(_store).Changed(made, PinMark.Free));
    }
}
