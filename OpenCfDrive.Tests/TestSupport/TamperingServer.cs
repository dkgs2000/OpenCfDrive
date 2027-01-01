using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Stands between rclone and a WebDAV server and passes everything on, except
/// what a test asks it to do to an upload (PUT): lose the connection half way,
/// hold it half way, refuse it, keep something else of it, misreport its size,
/// or put another PC's version in its place; and to refuse other requests.
/// </summary>
internal sealed class TamperingServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly string _target;
    private readonly ConcurrentDictionary<string, byte> _misreported = new(StringComparer.Ordinal);
    private int _loseConnections;
    private readonly ConcurrentDictionary<string, string> _sums = new(StringComparer.Ordinal);
    private int _misreport;
    private Func<byte[], byte[]>? _keep;
    private byte[]? _replacement;
    private int _refuse;
    private readonly ConcurrentDictionary<string, byte> _refused = new(StringComparer.Ordinal);
    private volatile TaskCompletionSource? _hold;
    private volatile TaskCompletionSource? _holdDownloads;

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

    private volatile TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a held upload is half way (an empty one: all here); a new one with each <see cref="Hold"/>.</summary>
    public TaskCompletionSource Held => _held;

    /// <summary>
    /// The next uploads lose their connection half way. What is there stays,
    /// as with <see cref="RefuseUploads"/>; with <see cref="ReplaceNextUpload"/>
    /// another PC's version is put there then.
    /// </summary>
    public void LoseConnections(int count) => Volatile.Write(ref _loseConnections, count);

    /// <summary>
    /// The next upload arrives whole and is kept, but its answer is lost: the
    /// connection breaks instead. The delete that rclone's WebDAV sends then
    /// is not passed on, as with <see cref="RefuseUploads"/>. With
    /// <see cref="RefuseLookupsAfterNextUpload"/>, nor can the file be asked
    /// for after that. So is the answer to the next request of another
    /// <paramref name="method"/>: a MOVE is made, and not known to be.
    /// </summary>
    public void LoseNextAnswer(string method = "PUT") => Volatile.Write(ref _loseAnswer, method);

    private string? _loseAnswer;

    /// <summary>
    /// The delete that rclone's WebDAV sends after an upload that failed is
    /// passed on, as by a real server. Otherwise what was there stays.
    /// </summary>
    public bool PassesOnDeletes { get; set; }

    private volatile TaskCompletionSource? _silent;

    /// <summary>The server does not answer, as on a lost network, until <see cref="Answer"/>.</summary>
    public void FallSilent() => _silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>It answers again; what was asked meanwhile is lost.</summary>
    public void Answer() => Interlocked.Exchange(ref _silent, null)?.TrySetResult();

    private int _down;
    private volatile string _downSays = TunnelError;

    /// <summary>Cloudflare's words for a server that its tunnel does not reach.</summary>
    public const string TunnelError = "error code: 1033";
    private readonly ConcurrentQueue<string> _lookupsWhileDown = new();

    /// <summary>
    /// The server is down, and something in front of it (a tunnel, a proxy)
    /// answers every request with this, until <see cref="ComeBack"/>.
    /// Cloudflare's 530 is one that rclone does not ask again.
    /// </summary>
    /// <param name="says">What it answers; rclone passes that on in its error.</param>
    public void GoDown(int status = 530, string says = TunnelError)
    {
        _downSays = says;
        Volatile.Write(ref _down, status);
    }

    public void ComeBack() => Volatile.Write(ref _down, 0);

    /// <summary>How often a file or folder was asked for while the server was down (a folder's path ends in '/').</summary>
    public int LookupsWhileDown(string path) => _lookupsWhileDown.Count(p => p == path);

    /// <summary>The folder ("/docs/") that the server does not list, with <see cref="RefusesListingWith"/>; null for none.</summary>
    public string? RefusesListingOf { get; set; }

    /// <summary>403 Forbidden, or another status: 404 is a folder that is gone, which the one above still lists.</summary>
    public int RefusesListingWith { get; set; } = 403;

    /// <summary>Requests of this kind (MOVE, DELETE) are refused, with <see cref="RefusalStatus"/>; null for none.</summary>
    public string? Refuses { get; set; }

    /// <summary>Of the MOVE requests, only those to a path that ends like this are refused; null for all.</summary>
    public string? RefusesOnlyTo { get; set; }

    /// <summary>How a request is refused: 403 Forbidden (not allowed), or another status (409 Conflict, which rclone does not ask again).</summary>
    public int RefusalStatus { get; set; } = 403;

    /// <summary>
    /// After the next upload, a file asked for by itself is refused, once
    /// rclone has had the one answer that ends its upload.
    /// </summary>
    public void RefuseLookupsAfterNextUpload() => Volatile.Write(ref _refuseLookups, 1);

    /// <summary>Lookups are answered again.</summary>
    public void AnswerLookups() => Volatile.Write(ref _refuseLookups, 0);

    /// <summary>How many lookups were refused.</summary>
    public int RefusedLookups => Volatile.Read(ref _refusedLookups);

    private int _refuseLookups; // 1: after the next upload; 2: after the next lookup; 3: now
    private int _refusedLookups;

    /// <summary>The paths of the deletes asked for, in order.</summary>
    public ConcurrentQueue<string> Deletes { get; } = new();

    /// <summary>Says a SHA-1 and an MD5 of what it keeps of each upload, as ownCloud does: the engine asks for the first, rclone's own check compares the second.</summary>
    public bool SaysChecksums { get; set; }

    /// <summary>The next upload's size is misreported when rclone asks, until the file is sent again or deleted.</summary>
    public void MisreportNextUpload() => Volatile.Write(ref _misreport, 1);

    /// <summary>Takes the next upload, and keeps this of it.</summary>
    public void KeepOfNextUpload(Func<byte[], byte[]> keep) => Volatile.Write(ref _keep, keep);

    /// <summary>Right after the next upload, before it is answered, another PC puts its own version there.</summary>
    public void ReplaceNextUpload(string content) => Volatile.Write(ref _replacement, System.Text.Encoding.UTF8.GetBytes(content));

    /// <summary>
    /// The next uploads are refused: too large. What was there stays, as on
    /// storage that replaces a file whole (S3): rclone's WebDAV deletes the
    /// file after an upload that failed, and that is not passed on.
    /// Unless it <see cref="PassesOnDeletes"/>.
    /// </summary>
    public void RefuseUploads(int count) => Volatile.Write(ref _refuse, count);

    /// <summary>Uploads stop half way until <see cref="Release"/>.</summary>
    public void Hold()
    {
        _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The uploads held go on.</summary>
    /// <param name="holdTheNext">Those that start after them are held in turn, with a new <see cref="Held"/>.</param>
    public void Release(bool holdTheNext = false)
    {
        TaskCompletionSource? next = null;
        if (holdTheNext)
        {
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Interlocked.Exchange(ref _hold, next)?.TrySetResult();
    }

    private readonly ConcurrentDictionary<string, (TaskCompletionSource Held, TaskCompletionSource Release)> _heldUploads = new(StringComparer.Ordinal);

    /// <summary>The uploads of one file ("big.txt", also under rclone's temporary name) are not read until <see cref="ReleaseUploadOf"/>.</summary>
    /// <returns>Completes when one is held.</returns>
    public Task HoldUploadOf(string name)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _heldUploads[name] = (held, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        return held.Task;
    }

    /// <summary>It goes on, or is answered for if the server is down by now.</summary>
    public void ReleaseUploadOf(string name)
    {
        if (_heldUploads.TryRemove(name, out var upload))
        {
            upload.Release.TrySetResult();
        }
    }

    /// <summary>The files downloaded (GET), in order.</summary>
    public ConcurrentQueue<string> Downloads { get; } = new();

    /// <summary>The first download held by <see cref="HoldDownloads"/> got here.</summary>
    public TaskCompletionSource DownloadHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Downloads are not answered until <see cref="ReleaseDownloads"/>.</summary>
    public void HoldDownloads() => _holdDownloads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseDownloads() => Interlocked.Exchange(ref _holdDownloads, null)?.TrySetResult();

    private string? _holdListing;
    private readonly TaskCompletionSource _listingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The listing held by <see cref="HoldNextListing"/> got here.</summary>
    public TaskCompletionSource ListingHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The next listing of this folder is answered by what the server has when
    /// it is asked for, but not until <see cref="ReleaseListing"/>.
    /// </summary>
    public void HoldNextListing(string path) => Volatile.Write(ref _holdListing, path.Trim('/'));

    public void ReleaseListing() => _listingRelease.TrySetResult();

    private volatile string? _unlisted;

    /// <summary>
    /// The listings of its folder leave this file or folder (no '/' at its
    /// end) out, as where a server lists what it has only a while later; null:
    /// they have everything again. Asked for by itself it is there.
    /// </summary>
    public void LeaveOutOfListings(string? path) => _unlisted = path;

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
        if (_silent is { } silent)
        {
            await silent.Task.ConfigureAwait(false);
            context.Response.Abort();
            return;
        }

        var request = context.Request;
        var path = Uri.UnescapeDataString(request.Url!.AbsolutePath);
        if (await IsAnsweredForAsync(context, path).ConfigureAwait(false))
        {
            return;
        }

        var body = new MemoryStream();
        if (request.HttpMethod == "PUT")
        {
            Uploads.Enqueue(path);
            if (_heldUploads.FirstOrDefault(held => path.Contains(held.Key, StringComparison.Ordinal)).Value is { Held: { } reached, Release: { } release })
            {
                reached.TrySetResult();
                await release.Task.ConfigureAwait(false);
                if (await IsAnsweredForAsync(context, path).ConfigureAwait(false))
                {
                    return;
                }
            }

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
                    _refused[path] = 0;
                    await PutReplacementAsync(request).ConfigureAwait(false);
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

            // An empty file has no half way: it is held once it is all here.
            if (hold is not null)
            {
                Held.TrySetResult();
                await hold.Task.ConfigureAwait(false);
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

            _misreported.TryRemove(path, out _);
            if (Interlocked.Exchange(ref _misreport, 0) == 1)
            {
                _misreported[path] = 0;
            }

            if (Interlocked.Exchange(ref _keep, null) is { } keep)
            {
                body = new MemoryStream(keep(body.ToArray()));
            }

            if (SaysChecksums)
            {
                var kept = body.ToArray();
                _sums[path] = $"SHA1:{Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(kept))} MD5:{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(kept))}";
            }
        }
        else
        {
            if (request.HttpMethod == "PROPFIND")
            {
                _lookups.Enqueue(path);
            }

            if (request.HttpMethod == "PROPFIND" && request.Headers["Depth"] == "1" && path == RefusesListingOf)
            {
                context.Response.StatusCode = RefusesListingWith;
                context.Response.Close();
                return;
            }

            var refusedLookup = request.HttpMethod == "PROPFIND" && Volatile.Read(ref _refuseLookups) == 3;
            var refused = request.HttpMethod == Refuses &&
                          (RefusesOnlyTo is null || request.Headers["Destination"]?.EndsWith(RefusesOnlyTo, StringComparison.Ordinal) == true);
            if (refusedLookup || refused)
            {
                if (refusedLookup)
                {
                    Interlocked.Increment(ref _refusedLookups);
                }

                var status = refusedLookup ? 403 : RefusalStatus;
                context.Response.StatusCode = status;
                context.Response.StatusDescription = status switch { 403 => "Forbidden", 409 => "Conflict", _ => "Refused" };
                context.Response.Close();
                return;
            }

            if (request.HttpMethod == "PROPFIND")
            {
                Interlocked.CompareExchange(ref _refuseLookups, 3, 2);
            }

            if (request.HttpMethod == "GET")
            {
                Downloads.Enqueue(path);
                if (_holdDownloads is { } hold)
                {
                    DownloadHeld.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                    if (await IsAnsweredForAsync(context, path).ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }

            if (request.HttpMethod == "DELETE")
            {
                Deletes.Enqueue(path);
            }

            await request.InputStream.CopyToAsync(body).ConfigureAwait(false);
            if (request.HttpMethod == "DELETE" && _refused.TryRemove(path, out _) && !PassesOnDeletes)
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
        if (Volatile.Read(ref _loseAnswer) == request.HttpMethod && Interlocked.Exchange(ref _loseAnswer, null) is not null)
        {
            _refused[path] = 0;
            Interlocked.CompareExchange(ref _refuseLookups, 3, 1);
            context.Response.Abort();
            return;
        }

        if (request.HttpMethod == "PROPFIND" && request.Headers["Depth"] == "1" && Volatile.Read(ref _holdListing) is { } held &&
            path.Trim('/') == held && Interlocked.CompareExchange(ref _holdListing, null, held) == held)
        {
            ListingHeld.TrySetResult();
            await _listingRelease.Task.ConfigureAwait(false);
        }

        if (request.HttpMethod == "PROPFIND" && request.Headers["Depth"] == "1" && _unlisted is { } unlisted &&
            path.TrimEnd('/') == unlisted[..unlisted.LastIndexOf('/')])
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(Regex.Replace(
                text, $@"<(\w+):response><\1:href>{Regex.Escape(unlisted)}/?</\1:href>.*?</\1:response>", string.Empty, RegexOptions.Singleline));
        }

        if (request.HttpMethod == "DELETE")
        {
            _misreported.TryRemove(path, out _);
        }
        else if (request.HttpMethod == "PROPFIND" && _misreported.ContainsKey(path))
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(Regex.Replace(text, @"(getcontentlength>)\d+(<)", "${1}1${2}"));
        }
        else if (request.HttpMethod == "PROPFIND" && _sums.TryGetValue(path, out var sum))
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(new Regex(@"(<\w+:prop>)").Replace(
                text, $"$1<checksums xmlns=\"http://owncloud.org/ns\"><checksum>{sum}</checksum></checksums>", 1));
        }
        else if (request.HttpMethod == "PUT")
        {
            Interlocked.CompareExchange(ref _refuseLookups, 2, 1);
            await PutReplacementAsync(request).ConfigureAwait(false);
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

    /// <summary>While the server is down: its tunnel's answer.</summary>
    private async Task<bool> IsAnsweredForAsync(HttpListenerContext context, string path)
    {
        var status = Volatile.Read(ref _down);
        if (status == 0)
        {
            return false;
        }

        if (context.Request.HttpMethod == "PROPFIND")
        {
            _lookupsWhileDown.Enqueue(path);
        }

        await context.Request.InputStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        var says = System.Text.Encoding.UTF8.GetBytes(_downSays);
        context.Response.StatusCode = status;
        context.Response.ContentLength64 = says.Length;
        await context.Response.OutputStream.WriteAsync(says).ConfigureAwait(false);
        context.Response.Close();
        return true;
    }

    private async Task PutReplacementAsync(HttpListenerRequest request)
    {
        if (Interlocked.Exchange(ref _replacement, null) is not { } replacement)
        {
            return;
        }

        using var other = new HttpRequestMessage(HttpMethod.Put, _target + request.RawUrl) { Content = new ByteArrayContent(replacement) };
        other.Headers.TryAddWithoutValidation("Authorization", request.Headers["Authorization"]);
        other.Headers.TryAddWithoutValidation("X-OC-Mtime", "1000000000"); // in 2001
        using var put = await _http.SendAsync(other).ConfigureAwait(false);
        put.EnsureSuccessStatusCode();
    }

    public void Dispose()
    {
        Release();
        foreach (var name in _heldUploads.Keys)
        {
            ReleaseUploadOf(name);
        }

        ReleaseDownloads();
        ReleaseListing();
        _listener.Close();
        _http.Dispose();
    }
}
