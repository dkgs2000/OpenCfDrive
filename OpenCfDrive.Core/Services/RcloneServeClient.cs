using System.Net;
using System.Net.Http.Headers;

namespace OpenCfDrive.Core.Services;

/// <summary>
/// Reads object bytes from the rclone daemon's <c>--rc-serve</c> HTTP server.
/// Verified against rclone v1.75.2: the URL shape is
/// <c>http://host:port/[remote:path]/relative/file</c> and byte ranges are
/// honoured with HTTP 206 + Content-Range. Only the remote's root goes in the
/// brackets; a path the remote has (<c>remote:folder</c>) goes in the URL's
/// path, as every other request sends it (see RcloneRcClient.AsFolderRoot for
/// why a folder is never opened as a root without a trailing slash).
/// </summary>
public sealed class RcloneServeClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _remoteRoot;
    private readonly string[] _basePath;
    private long _bytesFetched;

    public RcloneServeClient(string rcUrl, string remote)
        : this(new RcloneEndpoint(rcUrl), remote)
    {
    }

    public RcloneServeClient(RcloneEndpoint endpoint, string remote)
    {
        _baseUrl = endpoint.BaseUrl;
        var (root, basePath) = RcloneRcClient.SplitRemote(remote);
        _remoteRoot = root;
        _basePath = basePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        _httpClient = endpoint.CreateHttpClient(TimeSpan.FromMinutes(30));
    }

    /// <summary>Total payload bytes read from rclone; proves range hydration.</summary>
    public long BytesFetched => Interlocked.Read(ref _bytesFetched);

    public Uri BuildUri(string remoteRelativePath)
    {
        var segments = _basePath
            .Concat(remoteRelativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            .Select(Uri.EscapeDataString);

        return new Uri($"{_baseUrl}/[{_remoteRoot}]/{string.Join('/', segments)}");
    }

    /// <summary>
    /// Requests exactly <paramref name="length"/> bytes at <paramref name="offset"/>.
    /// When the server ignores Range and returns 200 the stream is advanced
    /// manually so callers always observe the requested window.
    /// </summary>
    /// <param name="check">
    /// For a caller that must read one version: called with what rclone says
    /// of the file it serves (<see cref="ServedVersion"/>) before any of its
    /// bytes are read, and throws to refuse them. rclone does not do it
    /// itself: it ignores If-Range, If-Match and If-Unmodified-Since.
    /// </param>
    public async Task<Stream> OpenRangeAsync(
        string remoteRelativePath,
        long offset,
        long length,
        CancellationToken cancellationToken = default,
        Action<ServedVersion>? check = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(remoteRelativePath));
        if (offset > 0 || length >= 0)
        {
            request.Headers.Range = length >= 0
                ? new RangeHeaderValue(offset, offset + length - 1)
                : new RangeHeaderValue(offset, null);
        }

        var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        // A range the file no longer has (it shrank below it, or is empty):
        // the answer is 416 with the size the file has (bytes */N), which is
        // another version for the check too.
        if (check is not null &&
            response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            response.Content.Headers.ContentRange?.Length is { } total)
        {
            try
            {
                check(new ServedVersion(total, response.Content.Headers.LastModified));
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        response.EnsureSuccessStatusCode();

        var partial = response.StatusCode == HttpStatusCode.PartialContent;
        if (check is not null)
        {
            try
            {
                check(new ServedVersion(
                    partial ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength,
                    response.Content.Headers.LastModified));
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);

        if (partial)
        {
            return new LengthLimitedStream(stream, length, CountBytes);
        }

        // Server ignored the range request (200 OK): discard the prefix.
        if (offset > 0)
        {
            await SkipAsync(stream, offset, cancellationToken);
        }

        return new LengthLimitedStream(stream, length, CountBytes);
    }

    private static async Task SkipAsync(Stream stream, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        var remaining = count;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                cancellationToken);
            if (read == 0)
            {
                break;
            }

            remaining -= read;
        }
    }

    private void CountBytes(int count) => Interlocked.Add(ref _bytesFetched, count);

    public void ResetBytesFetched() => Interlocked.Exchange(ref _bytesFetched, 0);

    public void Dispose() => _httpClient.Dispose();

    /// <summary>Bounded read-only view over a stream, used for exact range reads.</summary>
    private sealed class LengthLimitedStream(Stream inner, long limit, Action<int>? onRead = null) : Stream
    {
        private long _remaining = limit < 0 ? long.MaxValue : limit;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => limit < 0 ? inner.Length : limit;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(count, _remaining);
            var read = inner.Read(buffer, offset, toRead);
            _remaining -= read;
            onRead?.Invoke(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var read = await inner.ReadAsync(buffer[..toRead], cancellationToken);
            _remaining -= read;
            onRead?.Invoke(read);
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// What rclone says of a file as it serves it: the size it has now (the
/// total of Content-Range, or Content-Length without a range) and its time,
/// to the second (Last-Modified). Each is null when the answer does not
/// give it. rclone 1.76 sends both, and no ETag or hash.
/// </summary>
public readonly record struct ServedVersion(long? Size, DateTimeOffset? Modified);
