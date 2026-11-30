using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Stands between rclone and a WebDAV server and passes everything on, except
/// what a test asks it to do to an upload (PUT): lose the connection half way,
/// hold it half way, or misreport the size of what arrived.
/// </summary>
internal sealed class TamperingServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly string _target;
    private readonly ConcurrentDictionary<string, byte> _misreported = new(StringComparer.Ordinal);
    private int _loseConnections;
    private int _misreport;
    private int _refuse;
    private readonly ConcurrentDictionary<string, byte> _refused = new(StringComparer.Ordinal);
    private volatile TaskCompletionSource? _hold;

    public TamperingServer(string target)
    {
        _target = target.TrimEnd('/');
        Url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url { get; }

    private readonly ConcurrentQueue<string> _lookups = new();

    /// <summary>How often a file was asked for by itself.</summary>
    public int Lookups(string path) => _lookups.Count(p => p == path);

    /// <summary>The paths of the uploads that began, in order.</summary>
    public ConcurrentQueue<string> Uploads { get; } = new();

    /// <summary>Completes when a held upload is half way.</summary>
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The next uploads lose their connection half way.</summary>
    public void LoseConnections(int count) => Volatile.Write(ref _loseConnections, count);

    /// <summary>The next upload's size is misreported when rclone asks, until it deletes the file.</summary>
    public void MisreportNextUpload() => Volatile.Write(ref _misreport, 1);

    /// <summary>
    /// The next uploads are refused: too large. What was there stays, as on
    /// storage that replaces a file whole (S3): rclone's WebDAV deletes the
    /// file after an upload that failed, and that is not passed on.
    /// </summary>
    public void RefuseUploads(int count) => Volatile.Write(ref _refuse, count);

    /// <summary>Uploads stop half way until <see cref="Release"/>.</summary>
    public void Hold() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => Interlocked.Exchange(ref _hold, null)?.TrySetResult();

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(context).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or HttpRequestException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    context.Response.Abort(); // the client left, or the test ended
                }
            });
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var path = Uri.UnescapeDataString(request.Url!.AbsolutePath);
        var body = new MemoryStream();
        if (request.HttpMethod == "PUT")
        {
            Uploads.Enqueue(path);
            var buffer = new byte[64 * 1024];
            var half = Math.Max(1, request.ContentLength64 / 2);
            var lose = Interlocked.Decrement(ref _loseConnections) >= 0;
            var hold = _hold;
            int read;
            while ((read = await request.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                body.Write(buffer, 0, read);
                if (body.Length < half)
                {
                    continue;
                }

                if (lose)
                {
                    context.Response.Abort();
                    return;
                }

                if (hold is not null)
                {
                    Held.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                    hold = null;
                }
            }

            if (Interlocked.Decrement(ref _refuse) >= 0)
            {
                _refused[path] = 0;
                context.Response.StatusCode = 413;
                context.Response.StatusDescription = "Payload Too Large";
                context.Response.Close();
                return;
            }

            // A client that left sent less than it said.
            if (body.Length < request.ContentLength64)
            {
                context.Response.Abort();
                return;
            }

            if (Interlocked.Exchange(ref _misreport, 0) == 1)
            {
                _misreported[path] = 0;
            }
        }
        else
        {
            if (request.HttpMethod == "PROPFIND")
            {
                _lookups.Enqueue(path);
            }

            await request.InputStream.CopyToAsync(body).ConfigureAwait(false);
            if (request.HttpMethod == "DELETE" && _refused.TryRemove(path, out _))
            {
                context.Response.StatusCode = 204;
                context.Response.Close();
                return;
            }
        }

        using var message = new HttpRequestMessage(new HttpMethod(request.HttpMethod), _target + request.RawUrl);
        if (body.Length > 0 || request.HttpMethod == "PUT")
        {
            message.Content = new ByteArrayContent(body.ToArray());
        }

        foreach (var name in request.Headers.AllKeys.OfType<string>())
        {
            if (name is "Host" or "Content-Length" or "Connection" or "Transfer-Encoding" or "Expect" or "Accept-Encoding")
            {
                continue;
            }

            var value = request.Headers[name]!.Replace(Url, _target, StringComparison.OrdinalIgnoreCase); // a move's Destination
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var answer = await _http.SendAsync(message).ConfigureAwait(false);
        var bytes = await answer.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (request.HttpMethod == "DELETE")
        {
            _misreported.TryRemove(path, out _);
        }
        else if (request.HttpMethod == "PROPFIND" && _misreported.ContainsKey(path))
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(Regex.Replace(text, @"(getcontentlength>)\d+(<)", "${1}1${2}"));
        }

        context.Response.StatusCode = (int)answer.StatusCode;
        foreach (var header in answer.Headers.Concat(answer.Content.Headers))
        {
            if (header.Key is not ("Transfer-Encoding" or "Content-Length" or "Connection" or "Keep-Alive" or "Date" or "Server"))
            {
                context.Response.Headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        if (request.HttpMethod != "HEAD")
        {
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }

        context.Response.Close();
    }

    public void Dispose()
    {
        Release();
        _listener.Close();
        _http.Dispose();
    }
}
