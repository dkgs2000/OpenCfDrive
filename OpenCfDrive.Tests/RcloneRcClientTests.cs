using System.Net;
using System.Net.Sockets;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// A folder that rclone opens as the root of an fs (a folder rename) is
/// named with a trailing slash. Without it the WebDAV backend asks for it as
/// a file first, which a server behind a TLS proxy answers with a redirect to
/// http:// that rclone refuses (seen on a real server: every folder rename
/// failed).
/// </summary>
public sealed class RcloneRcClientTests
{
    [Theory]
    [InlineData("webdav:", "webdav:")]
    [InlineData("webdav:New folder", "webdav:New folder/")]
    [InlineData("webdav:a/b/", "webdav:a/b/")]
    [InlineData("s3:bucket/dir", "s3:bucket/dir/")]
    [InlineData("crypt,password=x:secret", "crypt,password=x:secret/")]
    public void AsFolderRoot_EndsAFolderWithASlash(string fs, string expected) =>
        Assert.Equal(expected, RcloneRcClient.AsFolderRoot(fs));

    /// <summary>rclone repeats the whole request in a failed call's answer; the user is shown the error.</summary>
    [Theory]
    [InlineData("""{"error": "a <b> \"c\"", "input": {"srcFs": "C:\\Users"}, "status": 500}""", """{"error":"a <b> \"c\""}""")]
    [InlineData("502 Bad Gateway", "502 Bad Gateway")]
    [InlineData("{\"input\": 1}", "{\"input\": 1}")]
    public void ErrorOf_KeepsTheErrorOnly(string body, string expected) =>
        Assert.Equal(expected, RcloneRcClient.ErrorOf(body));

    /// <summary>
    /// An upload takes as long as it takes while rclone is there. An rclone
    /// that hangs, or whose PC is gone, never answers: the upload is given up
    /// and the server counts as out of reach. It held up everything else.
    /// </summary>
    [Fact]
    public async Task AnUpload_GoesOnWhileRcloneIsThere_AndIsGivenUpWhenItIsNot()
    {
        var localFile = Path.Combine(Path.GetTempPath(), $"opencfdrive-upload-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(localFile, "the-bytes");
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        using var asked = new SemaphoreSlim(0);
        var hangs = false;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    var path = context.Request.Url!.AbsolutePath;
                    if (path == "/operations/stat" || (path == "/rc/noop" && !Volatile.Read(ref hangs)))
                    {
                        await context.Response.OutputStream.WriteAsync("""{"item":null}"""u8.ToArray());
                        context.Response.Close();
                    }

                    if (path == "/rc/noop")
                    {
                        asked.Release();
                    }
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            using var rc = new RcloneRcClient(new RcloneEndpoint(url), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(300));
            var upload = rc.UploadFileAsync("e2e:", "folder", localFile);
            for (var i = 0; i < 8; i++)
            {
                Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(30)), "rclone was not asked whether it is there.");
            }

            Assert.False(upload.IsCompleted);

            Volatile.Write(ref hangs, true);
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => upload.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.True(ServerConnection.IsUnreachable(failure));
        }
        finally
        {
            listener.Stop();
            File.Delete(localFile);
        }
    }

    /// <summary>Windows asks a silent upload's other end whether it is still there, after a minute and within two.</summary>
    [Fact]
    public void AnUploadsConnection_IsKeptAlive()
    {
        using var socket = RcloneEndpoint.KeptAliveSocket();
        int Option(SocketOptionLevel level, SocketOptionName name) => (int)socket.GetSocketOption(level, name)!;

        Assert.NotEqual(0, Option(SocketOptionLevel.Socket, SocketOptionName.KeepAlive));
        var time = Option(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime);
        var tries = Option(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval) * Option(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount);
        Assert.Equal((60, 60), (time, tries));
    }

    /// <summary>
    /// Whether rclone reads this PC's files is asked until it says: an error
    /// is no answer. One kept all uploads off rclone's own copy until the
    /// service was started again.
    /// </summary>
    [Fact]
    public async Task WhetherRcloneSeesLocalFiles_IsAskedUntilItSays()
    {
        var localFile = Path.Combine(Path.GetTempPath(), $"opencfdrive-upload-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(localFile, "the-bytes");
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    var path = context.Request.Url!.AbsolutePath;
                    await context.Request.InputStream.CopyToAsync(Stream.Null);
                    calls.Enqueue(path);
                    context.Response.StatusCode = calls.Count == 1 ? 500 : 200;
                    await context.Response.OutputStream.WriteAsync(calls.Count == 1 ? """{"error":"busy"}"""u8.ToArray() : """{"item":{"Name":"x"}}"""u8.ToArray());
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            using var rc = new RcloneRcClient(url);
            for (var i = 0; i < 3; i++)
            {
                await rc.UploadFileAsync("e2e:", "folder", localFile).WaitAsync(TimeSpan.FromSeconds(30));
            }

            Assert.Equal(
                ["/operations/stat", "/operations/uploadfile", "/operations/stat", "/operations/copyfile", "/operations/copyfile"],
                calls);
        }
        finally
        {
            listener.Stop();
            File.Delete(localFile);
        }
    }

    /// <summary>
    /// A move is made, but its answer is lost: rclone's WebDAV would ask for it
    /// again by itself, and the server (rclone's own here, as others written in
    /// Go) clears the new name for that before it finds the old one gone. The
    /// move is asked for once, also where the drive's remote wraps the server's:
    /// it fails, and what was moved is there.
    /// </summary>
    [SkippableTheory]
    [InlineData("plain:")]
    [InlineData("alias:")]
    [InlineData("crypt:")]
    [InlineData("both:")]
    public async Task AMoveWhoseAnswerIsLost_IsAskedForOnce(string remote)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        using var http = new HttpClient();
        async Task Ask(string command, object payload)
        {
            using var response = await http.PostAsync($"{env.RcUrl}/{command}", new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        Task Add(string name, string type, object parameters) => Ask("config/create", new { name, type, parameters, opt = new { obscure = true } });
        await Add("plain", "webdav", new { url = server.Url, vendor = "other", user = "demo", pass = "demo" });
        await Add("alias", "alias", new { remote = "plain:" });
        await Add("crypt", "crypt", new { remote = "plain:hidden", password = "secret" });
        await Add("both", "alias", new { remote = "crypt:" });

        var here = Directory.CreateDirectory(Path.Combine(env.TempRoot, "here")).FullName;
        await File.WriteAllTextAsync(Path.Combine(here, "a.txt"), "the only copy");
        foreach (var path in new[] { "a.txt", "folder/x.txt" })
        {
            await Ask("operations/copyfile", new { srcFs = here, srcRemote = "a.txt", dstFs = remote, dstRemote = path });
        }

        using var rc = new RcloneRcClient(env.RcUrl);
        async Task IsMoved(Func<Task> move, string old, string renamed)
        {
            server.LoseNextAnswer("MOVE");
            await Assert.ThrowsAnyAsync<Exception>(move);
            Assert.Null(await rc.StatAsync(remote, old, ListingOptions.Default));
            Assert.Equal(13, (await rc.StatAsync(remote, renamed, ListingOptions.Default))?.Size);
        }

        await IsMoved(() => rc.MoveFileAsync(remote, "a.txt", "b.txt"), "a.txt", "b.txt");
        await IsMoved(() => rc.MoveDirectoryAsync(remote, "folder", "other"), "folder/x.txt", "other/x.txt");

        // And one that is answered.
        await rc.MoveFileAsync(remote, "b.txt", "c.txt");
        await rc.MoveDirectoryAsync(remote, "other", "again");
        Assert.NotNull(await rc.StatAsync(remote, "c.txt", ListingOptions.Default));
        Assert.NotNull(await rc.StatAsync(remote, "again/x.txt", ListingOptions.Default));
    }

    /// <summary>
    /// rclone opens the file by its path, a moment after the upload opened it.
    /// Renamed between the two, rclone does not find it: that is the rename,
    /// which the next sync sends, and no failed upload. A failure of a file
    /// still there stays one. And the upload's own handle lets the rename be.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACopyThatFailsAfterARename_IsTheRename(bool renamed)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"opencfdrive-upload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var localFile = Path.Combine(folder, "New Text Document.txt");
        await File.WriteAllTextAsync(localFile, "the-bytes");
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    await context.Request.InputStream.CopyToAsync(Stream.Null);
                    if (context.Request.Url!.AbsolutePath == "/operations/copyfile")
                    {
                        if (renamed)
                        {
                            File.Move(localFile, Path.Combine(folder, "renamed.txt"));
                        }

                        context.Response.StatusCode = 404;
                        await context.Response.OutputStream.WriteAsync("""{"error":"object not found","status":404}"""u8.ToArray());
                    }
                    else
                    {
                        await context.Response.OutputStream.WriteAsync("""{"item":{"Name":"x"}}"""u8.ToArray());
                    }

                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            using var rc = new RcloneRcClient(url);
            var upload = rc.UploadFileAsync("e2e:", "folder", localFile).WaitAsync(TimeSpan.FromSeconds(30));
            if (renamed)
            {
                var gone = await Assert.ThrowsAsync<LocalFileGoneException>(() => upload);
                Assert.IsAssignableFrom<FileNotFoundException>(gone);
                Assert.Contains("object not found", gone.Message);
                Assert.True(File.Exists(Path.Combine(folder, "renamed.txt")));
            }
            else
            {
                await Assert.ThrowsAsync<UploadFailedException>(() => upload);
            }
        }
        finally
        {
            listener.Stop();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A server that takes a file under rclone's temporary name but refuses
    /// to rename it over the one there, as Windows' FTP server does by
    /// default (the answer is what rclone 1.75 says of it): it counts as not
    /// taken yet, for the caller to look and send again, which goes in place,
    /// as do the ones after it. One that fails in place too is told, and the
    /// next goes under a temporary name again.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatRefusesTheRename_IsSentFilesInPlace()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Reads a Windows file id.");
        var localFile = Path.Combine(Path.GetTempPath(), $"opencfdrive-upload-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(localFile, "the-bytes");
        var inPlace = new List<bool>();
        var full = false;
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    using var body = await System.Text.Json.JsonDocument.ParseAsync(context.Request.InputStream);
                    var answer = """{"item":{"Name":"x"}}""";
                    if (context.Request.Url!.AbsolutePath == "/operations/copyfile")
                    {
                        inPlace.Add(body.RootElement.GetProperty("_config").GetProperty("Inplace").GetBoolean());
                        answer = !inPlace[^1] ? """{"error":"Move Rename failed: 550 \"Cannot create a file when that file already exists. \"","status":500}"""
                            : full ? """{"error":"update stor: 552 Disk full","status":500}"""
                            : "{}";
                        context.Response.StatusCode = answer == "{}" ? 200 : 500;
                    }

                    await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(answer));
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
            }
        });

        try
        {
            using var rc = new RcloneRcClient(url);
            Task Upload() => rc.UploadFileAsync("e2e:", "folder", localFile).WaitAsync(TimeSpan.FromSeconds(30));

            var refused = await Assert.ThrowsAsync<UploadFailedException>(Upload);
            Assert.False(refused.Answered);
            Assert.Contains("Rename failed: 550", refused.Message);
            await Upload();
            await Upload();
            full = true;
            Assert.True((await Assert.ThrowsAsync<UploadFailedException>(Upload)).Answered);
            await Assert.ThrowsAsync<UploadFailedException>(Upload);
            Assert.Equal([false, true, true, true, false], inPlace);
        }
        finally
        {
            listener.Stop();
            File.Delete(localFile);
        }
    }

    /// <summary>
    /// A look at the server that fails says why, in rclone's words: a server
    /// that cannot be reached is only told there. Taken for a failure of the
    /// file, each change made meanwhile counted as failed, not as waiting.
    /// </summary>
    [Theory]
    [InlineData("Propfind \\\"http://127.0.0.1:1/\\\": dial tcp 127.0.0.1:1: connect: connection refused", true)]
    [InlineData("read metadata failed: 502 Bad Gateway", false)]
    public async Task ALookThatFails_SaysWhetherTheServerWasThere(string error, bool unreachable)
    {
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 500;
                await context.Response.OutputStream.WriteAsync(
                    System.Text.Encoding.UTF8.GetBytes($$$"""{"error":"{{{error}}}","input":{"remote":"dial tcp.txt"},"status":500}"""));
                context.Response.Close();
            }
        });

        using var rc = new RcloneRcClient(url);
        foreach (var look in new Func<Task>[] { () => rc.StatAsync("e2e:", "dial tcp.txt"), () => rc.ListDirectoryAsync("e2e:", "") })
        {
            var failed = await Assert.ThrowsAsync<HttpRequestException>(() => look().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(unreachable, OpenCfDrive.Core.CloudFiles.ServerConnection.IsUnreachable(failed));
        }
    }

    /// <summary>
    /// A check asks whether the server is there. One that does not allow the
    /// name asked for (403) is; taken for one that is gone, its drive would
    /// stay offline for good. What rclone says of each, seen with v1.76.1.
    /// </summary>
    [Theory]
    [InlineData("read metadata failed: 403 Forbidden", true)] // WebDAV
    [InlineData("operation error S3: HeadObject, https response error StatusCode: 403, RequestID: , HostID: , api error Forbidden: Forbidden", true)]
    [InlineData("response error: {Access Denied} A process has requested access to an object but has not been granted those access rights.", true)] // SMB (its library's words, not seen)
    [InlineData("read metadata failed: error code: 1033: 530 ", false)] // Cloudflare, for a server that is down
    [InlineData("read metadata failed: error code: 502: 502 Bad Gateway", false)]
    [InlineData("operation error S3: HeadObject, https response error StatusCode: 530, RequestID: , HostID: , api error UnknownError: UnknownError", false)]
    [InlineData("read metadata failed: 401 Unauthorized", false)]
    public async Task ACheck_IsAnswered_AlsoByAServerThatDoesNotAllowIt(string error, bool answered)
    {
        using var listener = new HttpListener();
        var url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}/";
        listener.Prefixes.Add(url);
        listener.Start();
        _ = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 500;
            await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes($$$"""{"error":"{{{error}}}","status":500}"""));
            context.Response.Close();
        });

        using var rc = new RcloneRcClient(url);
        var check = Record.ExceptionAsync(() => rc.CheckServerAsync("e2e:"));
        var failure = await check.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(answered, failure is null);
    }

    /// <summary>A local folder is left as it is.</summary>
    [Theory]
    [InlineData(@"C:\Users\someone\OpenCfDrive")]
    [InlineData("C:/data")]
    [InlineData(@"\\server\share\folder")]
    [InlineData("relative-folder")]
    public void AsFolderRoot_LeavesALocalPathAlone(string fs) =>
        Assert.Equal(fs, RcloneRcClient.AsFolderRoot(fs));

    /// <summary>
    /// Downloads name only the remote's root in the brackets; its path goes in
    /// the URL's path, as every other request sends it.
    /// </summary>
    [Theory]
    [InlineData("webdav:", "a b/c.txt", "http://127.0.0.1:5572/[webdav:]/a%20b/c.txt")]
    [InlineData("webdav:Documents", "c.txt", "http://127.0.0.1:5572/[webdav:]/Documents/c.txt")]
    [InlineData("webdav:Documents/Work/", "sub/c.txt", "http://127.0.0.1:5572/[webdav:]/Documents/Work/sub/c.txt")]
    [InlineData("e2e:opencfdrive", "x.bin", "http://127.0.0.1:5572/[e2e:]/opencfdrive/x.bin")]
    public void ServeUri_PutsTheRemotesPathInTheUrl(string remote, string file, string expected)
    {
        using var serve = new RcloneServeClient("http://127.0.0.1:5572", remote);
        Assert.Equal(expected, serve.BuildUri(file).AbsoluteUri);
    }
}
