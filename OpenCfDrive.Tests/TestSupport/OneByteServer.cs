using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Answers every GET with the one byte "z" (or, failing, with a 500), once
/// <c>beforeAnswer</c> is done. A <paramref name="body"/> is sent instead,
/// optionally a <paramref name="chunkSize"/> at a time with a
/// <paramref name="pause"/> between pieces, for slow large downloads. A range
/// request gets just that range (206), as rclone's server answers: Windows can
/// ask for a large file in several ranges (<c>ignoreRange</c>: the whole body,
/// 200, as a server that does not do ranges answers). Each connection is
/// answered on its own, and one the client closes early (it has the range it
/// wanted) does not stop the next. <c>lastModified</c> is sent as rclone sends
/// a file's time (Last-Modified, to the second). <see cref="Body"/> and
/// <see cref="LastModified"/> can change between requests, as the file on a
/// server does; a range that starts past the body's end gets a 416 with the
/// size the body has (bytes */N), as HTTP servers answer;
/// <see cref="BreakAfter"/> cuts the next answer off, as a lost connection.
/// </summary>
internal sealed class OneByteServer : IDisposable
{
    private static readonly Regex RangeHeader = new(@"^Range:\s*bytes=(\d+)-(\d*)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<Task> _beforeAnswer;
    private readonly bool _fail;
    private readonly int _chunkSize;
    private readonly TimeSpan? _pause;
    private readonly bool _ignoreRange;

    public OneByteServer(
        Func<Task> beforeAnswer,
        bool fail = false,
        byte[]? body = null,
        int chunkSize = 0,
        TimeSpan? pause = null,
        bool ignoreRange = false,
        DateTimeOffset? lastModified = null)
    {
        _ignoreRange = ignoreRange;
        LastModified = lastModified;
        _beforeAnswer = beforeAnswer;
        _fail = fail;
        Body = body ?? "z"u8.ToArray();
        _chunkSize = chunkSize;
        _pause = pause;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => AnswerAsync(client));
            }
        });
    }

    public string Url { get; }

    /// <summary>The file served from the next request on.</summary>
    public byte[] Body { get; set; }

    /// <summary>The file's time sent from the next request on; none when null.</summary>
    public DateTimeOffset? LastModified { get; set; }

    /// <summary>The next answer ends after this many bytes of the file, its connection closed; null for whole answers.</summary>
    public long? BreakAfter { get; set; }

    /// <summary>Each request's first line ("GET /path HTTP/1.1").</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = new StringBuilder();
                var buffer = new byte[4096];
                while (!request.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var text = request.ToString();
                Requests.Enqueue(text.Split("\r\n")[0]);
                await _beforeAnswer();

                if (_fail)
                {
                    await stream.WriteAsync("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token);
                    return;
                }

                var body = Body;
                var lastModified = LastModified;
                var breakAfter = BreakAfter;
                BreakAfter = null;
                var timeHeader = lastModified is { } modified
                    ? $"Last-Modified: {modified.ToUniversalTime().ToString("r", System.Globalization.CultureInfo.InvariantCulture)}\r\n"
                    : "";

                // The range asked for, else the whole body.
                var (start, end, status) = (0L, body.Length - 1L, "200 OK");
                var range = RangeHeader.Match(text);
                if (range.Success && !_ignoreRange)
                {
                    start = long.Parse(range.Groups[1].Value);
                    if (start >= body.Length)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{body.Length}\r\nContent-Length: 0\r\n{timeHeader}Connection: close\r\n\r\n"), _stop.Token);
                        return;
                    }

                    end = range.Groups[2].Value.Length > 0 ? Math.Min(long.Parse(range.Groups[2].Value), body.Length - 1L) : body.Length - 1L;
                    status = "206 Partial Content";
                }

                var length = (int)(end - start + 1);
                var header = $"HTTP/1.1 {status}\r\nContent-Length: {length}\r\n" +
                             (status.StartsWith("206", StringComparison.Ordinal) ? $"Content-Range: bytes {start}-{end}/{body.Length}\r\n" : "") +
                             timeHeader +
                             "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);

                var sent = breakAfter is { } cut ? (int)Math.Min(cut, length) : length;
                var size = _chunkSize > 0 ? _chunkSize : Math.Max(sent, 1);
                for (var offset = 0; offset < sent; offset += size)
                {
                    await stream.WriteAsync(body.AsMemory((int)start + offset, Math.Min(size, sent - offset)), _stop.Token);
                    if (_pause is { } wait)
                    {
                        await Task.Delay(wait, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The client closed the connection, or the server is stopping.
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
