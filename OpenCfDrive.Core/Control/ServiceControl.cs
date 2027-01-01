using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.Control;

/// <summary>
/// How the app reaches a running service: a named pipe per drive that only
/// the same user can open. A request is one line ("status", "stop", "check",
/// "sync", "sync-scheduled"),
/// the answer one line of JSON; "watch" is answered with a line at every
/// change, as long as the connection stays open.
/// </summary>
public static class ServiceControl
{
    public const string StatusRequest = "status";
    public const string StopRequest = "stop";

    /// <summary>
    /// "Sync now": send what was changed here, and look at every opened folder
    /// on the server; answered once all were looked at, however long that
    /// takes. What is still being sent then goes on. The looking ends when the
    /// one who asked leaves.
    /// </summary>
    public const string CheckRequest = "check";

    /// <summary>The same, answered once what was changed here is sent too. For scripts and tests.</summary>
    public const string SyncRequest = "sync";

    /// <summary>
    /// A sync run as the interval starts one: only the folders that are due
    /// are asked about (see FolderPollSchedule), where "check" asks about all.
    /// For scripts and tests; answered once the run has finished.
    /// </summary>
    public const string ScheduledSyncRequest = "sync-scheduled";

    /// <summary>The files on their way and lately sent or downloaded (a <see cref="TransferList"/>).</summary>
    public const string TransfersRequest = "transfers";

    /// <summary>A <see cref="ServicePulse"/> line now and at every change, until either side leaves.</summary>
    public const string WatchRequest = "watch";

    /// <summary>
    /// How long a request whose answer may take any time waits for the service
    /// to take its connection. A running service takes it at once.
    /// </summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    internal static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The drive's pipe: "opencfdrive-&lt;hash of the folder&gt;", like its state database.</summary>
    public static string PipeName(string syncRoot) => SyncStatePaths.NameOf(syncRoot);

    /// <summary>The single-instance mutex the service holds for this drive while it runs.</summary>
    public static string InstanceMutexName(string syncRoot) => "Local\\" + PipeName(syncRoot);

    /// <summary>Whether a service runs for this drive (owns its mutex); asks it nothing, so it is instant.</summary>
    public static bool IsRunning(string syncRoot)
    {
        if (!Mutex.TryOpenExisting(InstanceMutexName(syncRoot), out var mutex))
        {
            return false;
        }

        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(TimeSpan.Zero))
                {
                    return true;
                }
            }
            catch (AbandonedMutexException)
            {
                // Its owner ended without releasing it; now this thread owns it.
            }

            mutex.ReleaseMutex();
            return false;
        }
    }

    /// <summary>The service's status, or null when none answers in time.</summary>
    public static async Task<ServiceStatus?> GetStatusAsync(
        string syncRoot, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var answer = await SendAsync(PipeName(syncRoot), StatusRequest, timeout, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ServiceStatus>(answer, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The drive's transfers, or null when no service answers in time, or one too old to know them.</summary>
    public static async Task<TransferList?> GetTransfersAsync(
        string syncRoot, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var answer = await SendAsync(PipeName(syncRoot), TransfersRequest, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            return answer is not null && JsonSerializer.Deserialize<TransferList>(answer, Json) is { Active: not null, Recent: not null } list ? list : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Asks the service to stop cleanly; true if it agreed.</summary>
    public static async Task<bool> RequestStopAsync(
        string syncRoot, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        await SendAsync(PipeName(syncRoot), StopRequest, timeout, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// Asks for a "sync now" (<see cref="CheckRequest"/>), and waits for it,
    /// however long it takes; true once every folder was looked at. False when
    /// no service answers, it failed, or the service stopped meanwhile. One
    /// that finished says nothing about the server: a drive that could not
    /// reach it is offline, as its status says.
    /// </summary>
    /// <param name="cancellationToken">Ends the looking, in the service too.</param>
    public static async Task<bool> RequestCheckAsync(string syncRoot, CancellationToken cancellationToken = default)
    {
        var answer = await SendAsync(PipeName(syncRoot), CheckRequest, Timeout.InfiniteTimeSpan, cancellationToken, ConnectTimeout).ConfigureAwait(false);
        if (answer is null)
        {
            return false;
        }

        try
        {
            using var parsed = JsonDocument.Parse(answer);
            return parsed.RootElement.ValueKind == JsonValueKind.Object &&
                   parsed.RootElement.TryGetProperty("synced", out var synced) &&
                   synced.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Watches the service: <paramref name="pulse"/> gets what it says at
    /// once, then each change, on the thread that read it. Returns once the
    /// service stops or is gone, or <paramref name="cancellationToken"/> is
    /// cancelled; true if any pulse came, false if none answered, or one too
    /// old to know the request.
    /// </summary>
    public static async Task<bool> WatchAsync(
        string syncRoot, Action<ServicePulse> pulse, TimeSpan connectTimeout, CancellationToken cancellationToken = default)
    {
        var any = false;
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", PipeName(syncRoot), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connecting.CancelAfter(connectTimeout);
                await pipe.ConnectAsync(connecting.Token).ConfigureAwait(false);
            }

            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(WatchRequest.AsMemory(), cancellationToken).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, leaveOpen: true);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                ServicePulse? next;
                try
                {
                    next = JsonSerializer.Deserialize<ServicePulse>(line, Json);
                }
                catch (JsonException)
                {
                    next = null;
                }

                // A service that does not know the request answers with an
                // error, which has no revision.
                if (next is not { Revision: > 0 })
                {
                    break;
                }

                any = true;
                pulse(next);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            // Gone, or never there.
        }

        return any;
    }

    /// <param name="timeout">For all of it: connecting, asking and the answer.</param>
    /// <param name="connectTimeout">
    /// For connecting alone, when the answer may take long: without a
    /// service, connecting goes on trying for as long as it is given.
    /// </param>
    internal static async Task<string?> SendAsync(
        string pipeName, string request, TimeSpan timeout, CancellationToken cancellationToken, TimeSpan? connectTimeout = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(timer.Token))
            {
                connecting.CancelAfter(connectTimeout ?? timeout);
                await pipe.ConnectAsync(connecting.Token).ConfigureAwait(false);
            }

            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(request.AsMemory(), timer.Token).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, leaveOpen: true);
            return await reader.ReadLineAsync(timer.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}
