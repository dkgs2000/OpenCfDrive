using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// Items on the server whose name Windows can't use are left out, and the
/// user is told. No drive is registered: the engine lists a stand-in for
/// rclone.
/// </summary>
public sealed class ServerNamesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-names", Guid.NewGuid().ToString("N"));
    private readonly SqliteMetadataStore _store;

    public ServerNamesTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "drive"));
        _store = new SqliteMetadataStore(Path.Combine(_folder, "state.db"));
        _store.Initialize();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData(".git")]
    [InlineData("...mixes")]
    [InlineData(" start")]
    [InlineData("a..b")]
    [InlineData("~$x.docx")]
    [InlineData("100% #1 [a] \u05e9\u05dc\u05d5\u05dd \U0001F600.txt")]
    public void ANameWindowsTakesAsItIs_IsUsable(string name) => Assert.True(ServerNames.IsUsable(name));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("docs ")]
    [InlineData("docs.")]
    [InlineData("a:b")]
    [InlineData(@"a\b")]
    [InlineData("what?.md")]
    [InlineData("Icon\r")]
    public void ANameWindowsRefusesOrChanges_IsNot(string name) => Assert.False(ServerNames.IsUsable(name));

    [Fact]
    public void ANameLongerThanWindowsAllows_IsNotUsable()
    {
        Assert.True(ServerNames.IsUsable(new string('x', 255)));
        Assert.False(ServerNames.IsUsable(new string('x', 256)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("work/")]
    public async Task ItemsWithSuchNames_AreLeftOut_LoggedOnce_AndListedAsNotSynced(string folder)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "drive", folder));
        using var rclone = new ListingRclone(folder, "ok.txt", "what?.md", "docs ");
        var problems = new ConcurrentQueue<string>();
        await using var engine = new CloudSyncEngine(
            Path.Combine(_folder, "drive"), "server:", new RcloneEndpoint(rclone.Url), _store.DbPath, folderChanged: _ => { }, itemChanged: _ => { });
        var givenUp = new ConcurrentQueue<string>();
        engine.ProblemReported += problems.Enqueue;
        engine.GivenUp += givenUp.Enqueue;

        for (var listing = 0; listing < 2; listing++)
        {
            await engine.ListNewRemoteEntriesAsync(folder.TrimEnd('/'), CancellationToken.None);
        }

        Assert.Equal(folder + "ok.txt", Assert.Single(_store.GetAll()).RemotePath);
        Assert.Equal(
            [
                $"Windows can't use the name of '{folder}what?.md', so it is not shown here. It stays on the server.",
                $"Windows can't use the name of '{folder}docs ', so it is not shown here. It stays on the server.",
            ],
            problems);
        Assert.Empty(givenUp);
        Assert.Equal([$"{folder}docs ", $"{folder}what?.md"], engine.NotSynced().Select(item => item.Path).Order(StringComparer.Ordinal));
        Assert.Equal(2, engine.Activity.NotReceived);
    }

    /// <summary>A database of an earlier version: no listing has them any more, which must not look like a delete on the server.</summary>
    [Fact]
    public void RowsOfSuchNames_GoWhenTheDatabaseIsOpened()
    {
        foreach (var path in (string[])["docs/", "docs/a.txt", "docs /", "docs /a.txt", "what?.md"])
        {
            _store.UpsertFile(path, Path.Combine(_folder, "drive", path), path, fileId: 0, isPlaceholder: true, isDirectory: path.EndsWith('/'), size: 1, modifiedUtc: null);
        }

        _store.Initialize();

        Assert.Equal(["docs/", "docs/a.txt"], _store.GetAll().Select(row => row.RemotePath).Order(StringComparer.Ordinal));
    }

    /// <summary>Answers every request as rclone does the listing of one folder.</summary>
    private sealed class ListingRclone : IDisposable
    {
        private readonly HttpListener _listener = new();

        public ListingRclone(string folder, params string[] names)
        {
            Url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = AnswerAsync(new { list = names.Select(name => new { Path = folder + name, Name = name, IsDir = false, Size = 5, ModTime = "2026-01-02T03:04:05Z" }) });
        }

        public string Url { get; }

        public void Dispose() => _listener.Close();

        private async Task AnswerAsync(object answer)
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    await JsonSerializer.SerializeAsync(context.Response.OutputStream, answer);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Closed: the test is over.
            }
        }
    }
}
