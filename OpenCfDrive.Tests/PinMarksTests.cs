using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>Which mark of a folder is a request: one it did not have when it was last seen, also before a restart.</summary>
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

    private static string Local(string remotePath) => Path.Combine(@"C:\drive", remotePath.TrimEnd('/').Replace('/', '\\'));

    [Fact]
    public void AMark_IsNewOnce_AndNotAfterARestart()
    {
        var marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.None));
        Assert.True(marks.Changed(Local("docs/"), PinMark.Keep));
        Assert.False(marks.Changed(Local("DOCS/"), PinMark.Keep));

        marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.Keep));
        Assert.True(marks.Changed(Local("docs/"), PinMark.Free));
        Assert.True(marks.Changed(Local("docs/"), PinMark.None));

        marks = new PinMarks(_store);
        Assert.False(marks.Changed(Local("docs/"), PinMark.None));
        Assert.True(marks.Changed(Local("docs/"), PinMark.Free));
    }

    /// <summary>A listing writes the folder's row again; a rename takes it along.</summary>
    [Fact]
    public void AMark_StaysWithTheFoldersRow()
    {
        new PinMarks(_store).Changed(Local("docs/sub/"), PinMark.Free);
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
        marks.Changed(Local("docs/"), PinMark.Free);
        marks.Changed(Local("docs/sub/"), PinMark.Keep);
        marks.Renamed(Local("docs/"), Local("papers/"));
        Assert.False(marks.Changed(Local("papers/"), PinMark.Free));
        Assert.False(marks.Changed(Local("papers/sub/"), PinMark.Keep));
        Assert.False(marks.Changed(Local("docs/"), PinMark.Free));
        Assert.True(marks.Changed(Local("docsx/"), PinMark.Free));
    }
}
