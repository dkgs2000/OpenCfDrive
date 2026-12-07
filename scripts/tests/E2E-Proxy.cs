// The end-to-end tests' proxy in front of an HTTP server (WebDAV or S3): the
// client's rclone reaches the server only through it, as a user's reaches a
// server behind a reverse proxy. It passes every request on as it came (the
// Host header too, which S3 signs), except that a test can have it hold the
// listing of one folder, as a server that answers but is slow to list a big
// folder: until the test lets it go, or until a request it names (the
// client's check of the server) has been answered.
//
//   E2E-Proxy <port> <server url> <log file>
//
// Asked over its own port, at /.e2e-proxy/ (no WebDAV or S3 path):
//   POST hold?folder=<name>[&until=<text>]  hold the next listing of a folder
//        of that name; with until, only until a request whose path or query
//        has that text has been answered
//   POST release                            let every held listing go on
//   GET  state                              {"held":n,"holding":n}: listings
//        held since the last hold, and held now
// A listing is let go after 6 minutes in any case: longer than the client
// waits for one.
#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property InvariantGlobalization=true

using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var port = int.Parse(args[0]);
var server = new Uri(args[1]);
var logPath = args[2];

var log = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
void Log(string line)
{
    lock (log)
    {
        log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
    }
}

using var client = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    AutomaticDecompression = System.Net.DecompressionMethods.None,
})
{
    Timeout = Timeout.InfiniteTimeSpan,
};

var holds = new Holds();

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = null;
    kestrel.Limits.MinRequestBodyDataRate = null;
    kestrel.Limits.MinResponseDataRate = null;
    kestrel.Listen(System.Net.IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
});
var app = builder.Build();
app.Run(HandleAsync);
Log($"Ready on 127.0.0.1:{port}, in front of {server}");
app.Run();

async Task HandleAsync(HttpContext context)
{
    var request = context.Request;
    var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
    if (request.Path.StartsWithSegments("/.e2e-proxy", out var command))
    {
        await AnswerTestAsync(context, command.Value ?? "");
        return;
    }

    var clock = Stopwatch.StartNew();
    var held = "";
    try
    {
        if (holds.Matching(request) is { } hold)
        {
            Log($"{request.Method} {target}: holding the listing of '{hold.Folder}'");
            await Task.WhenAny(hold.Released.Task, Task.Delay(TimeSpan.FromMinutes(6), context.RequestAborted)).ConfigureAwait(false);
            context.RequestAborted.ThrowIfCancellationRequested();
            held = $" (held {clock.ElapsedMilliseconds} ms)";
        }

        // Sent on as it came: S3 signs the path and query as the client wrote them.
        using var forward = new HttpRequestMessage(
            new HttpMethod(request.Method),
            new Uri(server.GetLeftPart(UriPartial.Authority) + target, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        var hasBody = request.ContentLength is not null || request.Headers.TransferEncoding.Count > 0;
        if (hasBody)
        {
            forward.Content = new StreamContent(request.Body);
        }

        foreach (var (name, values) in request.Headers)
        {
            if (IsHopByHop(name) || name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Expect", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!forward.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
            {
                forward.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
            }
        }

        forward.Headers.Host = request.Host.Value;

        using var response = await client.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (!IsHopByHop(name))
            {
                context.Response.Headers[name] = values.ToArray();
            }
        }

        if (response.Content.Headers.ContentLength is { } length)
        {
            context.Response.ContentLength = length;
        }

        if (!HttpMethods.IsHead(request.Method))
        {
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        }

        Log($"{request.Method} {target}{Depth(request)} -> {(int)response.StatusCode} in {clock.ElapsedMilliseconds} ms{held}");
        holds.Answered(target);
    }
    catch (Exception ex)
    {
        Log($"{request.Method} {target}{Depth(request)} failed after {clock.ElapsedMilliseconds} ms{held}: {ex.GetType().Name}: {ex.Message}");
        if (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
        else
        {
            context.Abort();
        }
    }
}

async Task AnswerTestAsync(HttpContext context, string command)
{
    var query = context.Request.Query;
    switch (command)
    {
        case "/hold":
            var folder = query["folder"].ToString();
            var until = query["until"].ToString();
            holds.Arm(folder, until);
            Log($"Test: hold the next listing of '{folder}'" + (until.Length > 0 ? $" until '{until}' is answered" : " until released"));
            break;
        case "/release":
            Log($"Test: release ({holds.Release()} held)");
            break;
        case "/state":
            break;
        default:
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
    }

    context.Response.ContentType = "application/json";
    await context.Response.WriteAsync($"{{\"held\":{holds.Held},\"holding\":{holds.Holding}}}");
}

static bool IsHopByHop(string name) =>
    name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase);

static string Depth(HttpRequest request) =>
    request.Headers.TryGetValue("Depth", out var depth) ? $" depth={depth}" : "";

/// <summary>The listing a test asked to hold, and the ones held.</summary>
sealed class Holds
{
    private readonly object _gate = new();
    private string _until = "";
    private Hold? _armed;
    private readonly List<Hold> _holding = [];
    private int _held;

    public int Held { get { lock (_gate) { return _held; } } }

    public int Holding { get { lock (_gate) { return _holding.Count; } } }

    public void Arm(string folder, string until)
    {
        lock (_gate)
        {
            _until = until;
            _armed = new Hold(folder);
            _held = 0;
        }
    }

    /// <summary>The hold for <paramref name="request"/>, if it is the listing a test asked to hold.</summary>
    public Hold? Matching(HttpRequest request)
    {
        lock (_gate)
        {
            if (_armed is not { } hold || !Lists(request, hold.Folder))
            {
                return null;
            }

            _armed = null;
            _holding.Add(hold);
            _held++;
            return hold;
        }
    }

    /// <summary>A request has been answered: holds waiting for it go on.</summary>
    public void Answered(string target)
    {
        lock (_gate)
        {
            if (_until.Length > 0 && _holding.Count > 0 && Uri.UnescapeDataString(target).Contains(_until, StringComparison.Ordinal))
            {
                ReleaseLocked();
            }
        }
    }

    public int Release()
    {
        lock (_gate)
        {
            _armed = null;
            return ReleaseLocked();
        }
    }

    private int ReleaseLocked()
    {
        var count = _holding.Count;
        foreach (var hold in _holding)
        {
            hold.Released.TrySetResult();
        }

        _holding.Clear();
        _until = "";
        return count;
    }

    /// <summary>
    /// Whether <paramref name="request"/> lists the folder <paramref name="folder"/>:
    /// a WebDAV PROPFIND of its children, or an S3 listing of the keys under it.
    /// </summary>
    private static bool Lists(HttpRequest request, string folder)
    {
        if (request.Method == "PROPFIND")
        {
            return request.Headers["Depth"] == "1" &&
                   Uri.UnescapeDataString(request.Path.Value ?? "").TrimEnd('/').EndsWith("/" + folder, StringComparison.Ordinal);
        }

        return HttpMethods.IsGet(request.Method) &&
               request.Query.ContainsKey("delimiter") &&
               request.Query["prefix"].ToString() is { } prefix &&
               (prefix == folder + "/" || prefix.EndsWith("/" + folder + "/", StringComparison.Ordinal));
    }
}

sealed class Hold(string folder)
{
    public string Folder { get; } = folder;

    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
