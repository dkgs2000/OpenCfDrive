using System.Net;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// Pins the rclone RC/serve contract our sync engine depends on. If rclone
/// changes these behaviours, these tests fail before the mount tests do.
/// Requires the rclone binary (it also serves the WebDAV server); skipped
/// otherwise.
/// </summary>
public class RcloneContractTests
{
    [SkippableFact]
    public void OperationsList_RequiresFsAndRemote_AndReturnsSeededFiles()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["alpha.txt"] = "content-for-alpha.txt"u8.ToArray(),
            ["beta.txt"] = "content-for-beta.txt"u8.ToArray(),
            ["nested/data.txt"] = "nested-content"u8.ToArray(),
        });

        using var client = new HttpClient();

        // fs alone is rejected by rclone 1.75 (it insists on both keys).
        using var partial = new StringContent(
            """{"fs":"e2e:","recursive":true}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var partialResponse = client.PostAsync($"{env.RcUrl}/operations/list", partial).GetAwaiter().GetResult();
        Assert.Equal(HttpStatusCode.BadRequest, partialResponse.StatusCode);

        var rc = new RcloneRcClient(env.RcUrl);
        var items = rc.ListFilesAsync(env.RemoteSpec).GetAwaiter().GetResult();

        Assert.Equal(4, items.Count); // alpha, beta, nested/ (dir), nested/data.txt
        Assert.Contains(items, i => i.Path == "alpha.txt" && i.Size == 21);
        Assert.Contains(items, i => i.Path == "beta.txt" && i.Size == 20);
        Assert.Contains(items, i => i.Path == "nested/data.txt" && i.Size == 14);
    }

    [SkippableFact]
    public void OperationsList_DoesNotRecurse_WhenOptRecurseIsAbsent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["root.txt"] = "root"u8.ToArray(),
            ["nested/data.txt"] = "nested-content"u8.ToArray(),
        });

        using var client = new HttpClient();
        using var content = new StringContent(
            """{"fs":"e2e:","remote":"","opt":{}}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = client.PostAsync($"{env.RcUrl}/operations/list", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();

        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        // Regression guard: nested children only appear with opt.recurse.
        Assert.Contains("root.txt", body);
        Assert.DoesNotContain("nested/data.txt", body);
    }

    [SkippableFact]
    public void RcServe_HonoursByteRanges()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["alpha.txt"] = "content-for-alpha.txt"u8.ToArray(),
        });

        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        using var stream = serve.OpenRangeAsync("alpha.txt", 8, 5).GetAwaiter().GetResult();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        Assert.Equal("for-a", System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [SkippableFact]
    public void RcServe_OpenEndedRange_StartsAtOffset()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["alpha.txt"] = "content-for-alpha.txt"u8.ToArray(),
        });

        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        using var stream = serve.OpenRangeAsync("alpha.txt", 12, -1).GetAwaiter().GetResult();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        Assert.Equal("alpha.txt", System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    /// <summary>
    /// rclone tells what it serves with every range: the size the file has
    /// now (the total of Content-Range) and its time (Last-Modified), which
    /// is the time its listing gives, cut to the second. It serves the first
    /// bytes of whatever version is there, so a download checks these against
    /// the version its placeholder describes, whose time the store took from
    /// a listing: a file that grew, or was rewritten at another time, is told
    /// from it, and the same version within a second is not.
    /// </summary>
    [SkippableFact]
    public void RcServe_TellsTheSizeAndTimeTheFileHasNow_WithEveryRange()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["alpha.txt"] = "v1"u8.ToArray(),
        });

        var rc = new RcloneRcClient(env.RcUrl);
        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        void AssertServedAsListed(long size)
        {
            var listed = Assert.Single(rc.ListFilesAsync(env.RemoteSpec).GetAwaiter().GetResult(), item => item.Path == "alpha.txt");
            var time = listed.ModifiedTime!.Value;
            ServedVersion? told = null;
            using var stream = serve.OpenRangeAsync("alpha.txt", 0, 2, check: served => told = served).GetAwaiter().GetResult();
            Assert.Equal(new ServedVersion(size, time.AddTicks(-(time.UtcTicks % TimeSpan.TicksPerSecond))), told);
        }

        AssertServedAsListed(2);

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "alpha.txt", "version-two"u8.ToArray());
        AssertServedAsListed(11);
    }

    /// <summary>
    /// A range the file no longer has, because it shrank below it or is empty
    /// now, still tells the size the file has there (in rclone's 416 answer),
    /// so a download is restarted as that version instead of failing.
    /// </summary>
    [SkippableTheory]
    [InlineData("", 0)]
    [InlineData("ab", 4)]
    public void RcServe_ARangeTheFileNoLongerHas_TellsTheSizeItHasNow(string now, long offset)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["alpha.txt"] = "0123456789"u8.ToArray(),
        });
        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "alpha.txt", System.Text.Encoding.UTF8.GetBytes(now));

        ServedVersion? told = null;
        var refused = Assert.Throws<IOException>(() => serve
            .OpenRangeAsync("alpha.txt", offset, 10 - offset, check: served =>
            {
                told = served;
                throw new IOException("another version");
            })
            .GetAwaiter()
            .GetResult());

        Assert.Equal("another version", refused.Message);
        Assert.Equal(now.Length, told?.Size);
    }

    /// <summary>
    /// A drive whose remote has a path ("remote:folder") downloads through the
    /// remote's root, the path in the URL: rclone never opens the folder
    /// itself as a root, which some servers answer with a redirect it refuses.
    /// </summary>
    [SkippableFact]
    public void RcServe_ARemoteWithAPath_ReadsThroughTheRemotesRoot()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["drive folder/sub/alpha.txt"] = "content-in-a-folder"u8.ToArray(),
        });

        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec + "drive folder/");
        Assert.Equal($"{env.RcUrl}/[{env.RemoteSpec}]/drive%20folder/sub/alpha.txt", serve.BuildUri("sub/alpha.txt").AbsoluteUri);
        using var stream = serve.OpenRangeAsync("sub/alpha.txt", 0, -1).GetAwaiter().GetResult();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        Assert.Equal("content-in-a-folder", System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [SkippableFact]
    public void Hashes_ComeWithListingsAndLookups_AndALocalFileHashesTheSame()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        var folder = Path.Combine(env.TempRoot, "hashed");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "a.txt");
        File.WriteAllText(file, "hello");
        const string helloMd5 = "md5:5d41402abc4b2a76b9719d911017c592";
        CreateRemote(env, "hashed", "alias", new { remote = folder });

        var rc = new RcloneRcClient(env.RcUrl);
        var listed = Assert.Single(rc.ListDirectoryAsync("hashed:", string.Empty, new ListingOptions("md5")).GetAwaiter().GetResult());
        Assert.Equal(helloMd5, listed.Hash);
        Assert.NotNull(listed.ModifiedTime);

        // Without times: one request for a whole folder on remotes like S3.
        var untimed = Assert.Single(rc.ListDirectoryAsync("hashed:", string.Empty, new ListingOptions("md5", WithTimes: false)).GetAwaiter().GetResult());
        Assert.Equal(helloMd5, untimed.Hash);
        Assert.Null(untimed.ModifiedTime);

        Assert.Equal(helloMd5, rc.StatAsync("hashed:", "a.txt", new ListingOptions("md5")).GetAwaiter().GetResult()?.Hash);
        Assert.Null(rc.StatAsync("hashed:", "a.txt").GetAwaiter().GetResult()?.Hash);

        // Any type rclone knows, a remote's own included.
        Assert.Equal(helloMd5["md5:".Length..], rc.HashLocalFileAsync(file, "md5").GetAwaiter().GetResult());
        Assert.Equal("6828031bd8f00600000000000500000000000000", rc.HashLocalFileAsync(file, "quickxor").GetAwaiter().GetResult());
    }

    [SkippableFact]
    public void Capabilities_TellTheHashToUse()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        CreateRemote(env, "mem", "memory", new { });
        CreateRemote(env, "disk", "alias", new { remote = env.TempRoot });
        var rc = new RcloneRcClient(env.RcUrl);

        // rclone's in-memory backend keeps MD5.
        Assert.Equal("md5", rc.GetCapabilitiesAsync("mem:").GetAwaiter().GetResult().HashType);

        // A local disk makes every hash by reading the file: none used.
        var local = rc.GetCapabilitiesAsync("disk:").GetAwaiter().GetResult();
        Assert.True(local.SlowHash);
        Assert.Null(local.HashType);

        // The WebDAV this environment serves: no hashes, no settable times.
        var webdav = rc.GetCapabilitiesAsync(env.RemoteSpec).GetAwaiter().GetResult();
        Assert.Null(webdav.HashType);
        Assert.False(webdav.KeepsFileTimes);
    }

    /// <summary>A named remote, as the drive is always given one ("name:path").</summary>
    private static void CreateRemote(RcloneTestEnvironment env, string name, string type, object parameters)
    {
        using var client = new HttpClient();
        using var content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { name, type, parameters }),
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = client.PostAsync($"{env.RcUrl}/config/create", content).GetAwaiter().GetResult();
        Assert.True(response.IsSuccessStatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
    }

    [SkippableTheory]
    [InlineData("upload-source.txt")]
    [InlineData("what？ 10：30.txt")] // full-width: rclone's own Windows encoding does not find these
    [InlineData("שלום café.txt")]
    [InlineData("50% #1 & more, a=b.txt")]
    public void UploadFile_LandsOnRemote_UnderItsName(string name)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        var localFile = Path.Combine(env.TempRoot, name);
        File.WriteAllText(localFile, "uploaded-through-rc");

        using var rc = new RcloneRcClient(env.RcUrl);
        Assert.True(rc.SeesLocalFilesAsync().GetAwaiter().GetResult());
        rc.UploadFileAsync("e2e:", "a folder/ünder", localFile).GetAwaiter().GetResult();

        var item = Assert.Single(rc.ListFilesAsync(env.RemoteSpec).GetAwaiter().GetResult(), i => !i.IsDirectory);
        Assert.Equal("a folder/ünder/" + name, item.Path);
        Assert.Equal(19, item.Size);
    }

    /// <summary>Also under a name rclone's own Windows encoding does not find.</summary>
    [SkippableTheory]
    [InlineData("plain.txt")]
    [InlineData("what？ 10：30.txt")]
    public void HashLocalFile_FindsTheFileUnderItsName(string name)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        var localFile = Path.Combine(env.TempRoot, name);
        File.WriteAllText(localFile, "x");
        using var rc = new RcloneRcClient(env.RcUrl);

        Assert.Equal("9dd4e461268c8034f5c8564e155c67a6", rc.HashLocalFileAsync(localFile, "md5").GetAwaiter().GetResult());
    }

    /// <summary>rclone's copy skips a file of the same size and time by default; an upload never is.</summary>
    [SkippableFact]
    public void UploadFile_ReplacesAFileOfTheSameSizeAndTime()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        var localFile = Path.Combine(env.TempRoot, "same.txt");
        using var rc = new RcloneRcClient(env.RcUrl);
        foreach (var content in new[] { "first one", "other one" })
        {
            File.WriteAllText(localFile, content);
            File.SetLastWriteTimeUtc(localFile, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            rc.UploadFileAsync("e2e:", string.Empty, localFile).GetAwaiter().GetResult();
            Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "same.txt"));
        }
    }

    /// <summary>
    /// rclone's move compares the two files first, and on a server that gives
    /// no hashes and keeps no file's time, by their size alone: taken for the
    /// same, the old one stayed and the moved one was deleted.
    /// </summary>
    [SkippableFact]
    public void MoveFile_ReplacesAFileOfTheSameSize()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["old.txt"] = "first one"u8.ToArray(),
            ["new.txt"] = "other one"u8.ToArray(),
        });
        using var rc = new RcloneRcClient(env.RcUrl);
        rc.MoveFileAsync("e2e:", "new.txt", "old.txt").GetAwaiter().GetResult();

        Assert.Equal("other one", RcloneTestEnvironment.GetFile(env.WebDavUrl, "old.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "new.txt"));
    }

    /// <summary>As before: a file a program is writing is not sent half written.</summary>
    [SkippableFact]
    public void UploadFile_RefusesAFileOpenForWriting()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start();
        var localFile = Path.Combine(env.TempRoot, "open.txt");
        File.WriteAllText(localFile, "half written");
        using var rc = new RcloneRcClient(env.RcUrl);
        using (new FileStream(localFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Throws<IOException>(() => rc.UploadFileAsync("e2e:", string.Empty, localFile).GetAwaiter().GetResult());
        }

        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "open.txt"));
    }

    /// <summary>
    /// An rclone that does not read this PC's files is sent the bytes; and an
    /// upload may take longer than other requests (it was cut off, and the
    /// drive taken for offline).
    /// </summary>
    [Fact]
    public async Task UploadFile_ToAnRcloneElsewhere_SendsTheBytes_AndHasNoTimeLimit()
    {
        var localFile = Path.Combine(Path.GetTempPath(), $"opencfdrive-upload-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(localFile, "the-bytes");
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        var arrived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    var path = context.Request.Url!.AbsolutePath;
                    calls.Enqueue(path);
                    using var reader = new StreamReader(context.Request.InputStream);
                    var body = await reader.ReadToEndAsync();
                    if (path == "/operations/uploadfile")
                    {
                        arrived.TrySetResult(body);
                        await answer.Task;
                    }
                    else if (path != "/operations/stat")
                    {
                        return; // never answered
                    }

                    var bytes = path == "/operations/stat" ? """{"item":null}"""u8.ToArray() : "{}"u8.ToArray();
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                });
            }
        });

        try
        {
            using var rc = new RcloneRcClient(new RcloneEndpoint(url), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
            var upload = rc.UploadFileAsync("e2e:", "folder", localFile);
            Assert.Contains("the-bytes", await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30)));

            // A request made after it runs into the limit: the upload, going on for longer, has not.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rc.GetCapabilitiesAsync("e2e:"));
            Assert.False(upload.IsCompleted);

            answer.SetResult();
            await upload.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.DoesNotContain("/operations/copyfile", calls);
        }
        finally
        {
            listener.Stop();
            File.Delete(localFile);
        }
    }

    /// <summary>
    /// rclone keeps an opened remote, with the folder IDs it remembers, while
    /// it is used. After this none is left, and the next request opens it anew.
    /// </summary>
    [SkippableFact]
    public async Task ForgetFolderIds_LeavesNoOpenedRemote_AndTheNextRequestWorks()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["alpha.txt"] = "alpha"u8.ToArray() });
        using var rc = new RcloneRcClient(env.RcUrl);
        using var client = new HttpClient();
        async Task<int> OpenedAsync()
        {
            using var response = await client.PostAsync($"{env.RcUrl}/fscache/entries", null);
            response.EnsureSuccessStatusCode();
            using var answer = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return answer.RootElement.GetProperty("entries").GetInt32();
        }

        Assert.Single(await rc.ListFilesAsync(env.RemoteSpec));
        Assert.NotEqual(0, await OpenedAsync());

        await rc.ForgetFolderIdsAsync();

        Assert.Equal(0, await OpenedAsync());
        Assert.Single(await rc.ListFilesAsync(env.RemoteSpec));
    }

    [SkippableFact]
    public void RcServe_ReturnsAllSeededBytes()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");

        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);

        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]>
        {
            ["blob.bin"] = payload,
        });

        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        using var stream = serve.OpenRangeAsync("blob.bin", 0, -1).GetAwaiter().GetResult();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        Assert.Equal(payload, buffer.ToArray());
    }
}
