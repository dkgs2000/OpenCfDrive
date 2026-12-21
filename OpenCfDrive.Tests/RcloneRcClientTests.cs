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
