using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace OpenCfDrive.Core.Services;

/// <summary>
/// Where an rclone remote control listens, and the login it wants. The rclone
/// OpenCfDrive runs itself has a random login for each run; one the user runs
/// has the login it was started with (--rc-user, --rc-pass).
/// </summary>
public sealed record RcloneEndpoint(string Url, string? User = null, string? Password = null)
{
    public string BaseUrl => Url.TrimEnd('/');

    /// <summary>The login as an HTTP header, or null when there is none.</summary>
    public AuthenticationHeaderValue? Authorization => User is null
        ? null
        : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}")));

    /// <summary>An HTTP client that sends the login with every request.</summary>
    public HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.Authorization = Authorization;
        return client;
    }

    /// <summary>
    /// An HTTP client for requests that may take as long as they take. Windows
    /// asks the other end of a silent connection whether it is still there, so
    /// one that is gone fails the request instead of leaving it to wait.
    /// </summary>
    public HttpClient CreatePatientHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = KeptAliveSocket();
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Authorization = Authorization;
        return client;
    }

    internal static Socket KeptAliveSocket()
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 6);
        return socket;
    }

    /// <summary>Never the password, even in a log line.</summary>
    public override string ToString() => User is null ? BaseUrl : $"{BaseUrl} (with a login)";
}
