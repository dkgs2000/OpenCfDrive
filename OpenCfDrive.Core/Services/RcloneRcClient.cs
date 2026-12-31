using System.Net.Http.Headers;
using System.Text.Json;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Services;

/// <summary>
/// What a listing or lookup returns besides names and sizes. Mime types are
/// never asked for: nothing uses them, and on some remotes (S3) each costs a
/// request per file.
/// </summary>
/// <param name="HashType">The hash to return with each file (rclone's name), or none.</param>
/// <param name="WithTimes">
/// Each file's time. On remotes where it costs a request per file (S3) a
/// listing without them is one request for the whole folder.
/// </param>
public sealed record ListingOptions(string? HashType = null, bool WithTimes = true)
{
    public static ListingOptions Default { get; } = new();
}

/// <summary>
/// Thin typed client over the rclone Remote Control API (rclone rcd).
///
/// Endpoint quirks verified against rclone v1.75.2:
///  - <c>operations/list</c> requires BOTH <c>fs</c> and <c>remote</c> keys.
///  - <c>operations/readfile</c> does not exist; raw bytes come from --rc-serve
///    (see <see cref="RcloneServeClient"/>).
///  - <c>operations/uploadfile</c> takes <c>fs</c>/<c>remote</c> as query
///    parameters and the payload in a multipart field named <c>file</c>. It is
///    rclone's rcat: a stream of unknown size.
///  - <c>operations/copyfile</c> takes the local folder as a remote of its own
///    (<see cref="LocalFolder"/>); with rclone's usual encoding for Windows a
///    name with a full-width ？ or ： is "object not found".
/// </summary>
public sealed partial class RcloneRcClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly HttpClient _uploads;
    private readonly TimeSpan _aliveInterval;
    private readonly string _rcUrl;
    private bool? _seesLocalFiles;

    public RcloneRcClient(string rcUrl)
        : this(new RcloneEndpoint(rcUrl))
    {
    }

    public RcloneRcClient(RcloneEndpoint endpoint)
        : this(endpoint, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1))
    {
    }

    /// <param name="requestTimeout">
    /// How long a request may take. Not an upload: however long the file takes
    /// on its way, rclone answers only then, and it gives up by itself on a
    /// server that takes nothing any more (its --timeout).
    /// </param>
    /// <param name="aliveInterval">How often rclone is asked, during an upload, whether it is still there; it has as long to answer.</param>
    internal RcloneRcClient(RcloneEndpoint endpoint, TimeSpan requestTimeout, TimeSpan aliveInterval)
    {
        _aliveInterval = aliveInterval;
        _rcUrl = endpoint.BaseUrl;
        _httpClient = endpoint.CreateHttpClient(requestTimeout);
        _uploads = endpoint.CreatePatientHttpClient();
    }

    public static (string Fs, string Remote) SplitRemote(string remotePath)
    {
        var value = remotePath.Trim();
        var colon = value.IndexOf(':');
        if (colon < 0)
        {
            return (value, string.Empty);
        }

        var fs = value[..(colon + 1)];
        var remote = value[(colon + 1)..].Trim('/');
        return (fs, remote);
    }

    /// <summary>
    /// Lists everything below <paramref name="remotePath"/>, recursively. Like
    /// <see cref="ListDirectoryAsync"/>, paths are relative to it.
    /// </summary>
    public Task<IReadOnlyList<CloudItem>> ListFilesAsync(string remotePath, CancellationToken cancellationToken = default) =>
        ListFilesAsync(remotePath, ListingOptions.Default, cancellationToken);

    public async Task<IReadOnlyList<CloudItem>> ListFilesAsync(string remotePath, ListingOptions options, CancellationToken cancellationToken = default)
    {
        var (fs, remote) = SplitRemote(remotePath);
        return RelativeTo(remote, await ListAsync(fs, remote, recurse: true, options, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Lists one directory (files and subdirectories, not recursive). The
    /// returned paths are relative to <paramref name="remotePath"/>, like the
    /// paths the metadata store and the serve client use.
    /// </summary>
    public Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(
        string remotePath,
        string relativeDirectory,
        CancellationToken cancellationToken = default) =>
        ListDirectoryAsync(remotePath, relativeDirectory, ListingOptions.Default, cancellationToken);

    public async Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(
        string remotePath,
        string relativeDirectory,
        ListingOptions options,
        CancellationToken cancellationToken = default)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var directory = relativeDirectory.Replace('\\', '/').Trim('/');
        var remote = string.Join('/', new[] { baseRemote, directory }.Where(p => p.Length > 0));

        var items = await ListAsync(fs, remote, recurse: false, options, cancellationToken).ConfigureAwait(false);
        return RelativeTo(baseRemote, items);
    }

    /// <summary>The <c>opt</c> of operations/list and operations/stat.</summary>
    private static Dictionary<string, object> ListingOpt(ListingOptions options, bool recurse)
    {
        var opt = new Dictionary<string, object> { ["recurse"] = recurse, ["noMimeType"] = true };
        if (!options.WithTimes)
        {
            opt["noModTime"] = true;
        }

        if (options.HashType is { } hashType)
        {
            opt["showHash"] = true;
            opt["hashTypes"] = new[] { hashType };
        }

        return opt;
    }

    /// <summary>
    /// operations/list reports paths relative to the fs root, which includes a
    /// configured sub path ("remote:bucket" lists "bucket/file"). The rest of
    /// the client works with paths relative to the configured remote.
    /// </summary>
    private static IReadOnlyList<CloudItem> RelativeTo(string baseRemote, IReadOnlyList<CloudItem> items)
    {
        if (baseRemote.Length == 0)
        {
            return items;
        }

        var prefix = baseRemote + "/";
        return items
            .Select(item => item.Path.StartsWith(prefix, StringComparison.Ordinal)
                ? new CloudItem
                {
                    Path = item.Path[prefix.Length..],
                    Name = item.Name,
                    IsDirectory = item.IsDirectory,
                    Size = item.Size,
                    ModifiedTime = item.ModifiedTime,
                    MimeType = item.MimeType,
                    Hash = item.Hash,
                }
                : item)
            .ToList();
    }

    private async Task<IReadOnlyList<CloudItem>> ListAsync(
        string fs,
        string remote,
        bool recurse,
        ListingOptions options,
        CancellationToken cancellationToken)
    {
        // rclone v1.75 ignores a top-level "recursive" key: recursion is a
        // listing option and must be sent as opt.recurse, otherwise nested
        // files are silently omitted from the namespace.
        var payload = new
        {
            fs,
            remote,
            opt = ListingOpt(options, recurse),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/list")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync("operations/list", response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);

        var items = new List<CloudItem>();
        if (!doc.RootElement.TryGetProperty("list", out var listElement) || listElement.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var entry in listElement.EnumerateArray())
        {
            if (ParseItem(entry, options.HashType) is { } item)
            {
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>
    /// One item's metadata (<c>operations/stat</c>), or null if there is
    /// nothing at that path. Costs the server one lookup, where listing the
    /// parent costs a read of the whole folder. The path is relative to
    /// <paramref name="remotePath"/>.
    /// </summary>
    public Task<CloudItem?> StatAsync(
        string remotePath,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        StatAsync(remotePath, relativePath, ListingOptions.Default, cancellationToken);

    public async Task<CloudItem?> StatAsync(
        string remotePath,
        string relativePath,
        ListingOptions options,
        CancellationToken cancellationToken = default)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var remote = string.Join('/', new[] { baseRemote, relativePath.Replace('\\', '/').Trim('/') }.Where(p => p.Length > 0));

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs, remote, opt = ListingOpt(options, recurse: false) }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync("operations/stat", response, cancellationToken).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!doc.RootElement.TryGetProperty("item", out var itemElement) || itemElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ParseItem(itemElement, options.HashType) is { } item ? RelativeTo(baseRemote, [item])[0] : null;
    }

    /// <summary>The name <see cref="CheckServerAsync"/> asks about.</summary>
    public const string CheckName = ".opencfdrive-check";

    /// <summary>
    /// One small request to the server, to tell whether it answers: a stat of
    /// one name in the drive's top folder. With filesOnly, rclone's
    /// operations/stat asks for that name alone and never lists a folder (a
    /// PROPFIND of depth 0 on WebDAV, a HEAD on S3), so it stays small however
    /// big the folder is. Whether the name is there does not matter, nor
    /// whether the server allows it to be asked for (403): it is there then
    /// too, and taken for gone it would stay so for good. Throws when the
    /// server cannot be reached, or answers with any other failure.
    /// </summary>
    public async Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var remote = baseRemote.Length == 0 ? CheckName : $"{baseRemote}/{CheckName}";

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs, remote, opt = new { filesOnly = true, noModTime = true, noMimeType = true } }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        try
        {
            await EnsureSuccessAsync("operations/stat", response, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (CloudFiles.UploadRetries.IsForbidden(ex.Message) || NotAllowed().IsMatch(ex.Message))
        {
            // The server is there.
        }
    }

    /// <summary>
    /// What else says that a server is there and does not allow it: S3's 403
    /// to a HEAD, which has no body to say AccessDenied in, and SMB's "Access
    /// Denied". Only for the check: it gives nothing up.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\b403\b|\baccess (is )?denied\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex NotAllowed();

    /// <param name="hashType">The hash asked for, kept as "type:value"; files without one have none.</param>
    private static CloudItem? ParseItem(JsonElement entry, string? hashType)
    {
        var path = entry.TryGetProperty("Path", out var pathProp) ? pathProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        DateTimeOffset? modified = null;
        if (entry.TryGetProperty("ModTime", out var modProp) && modProp.ValueKind == JsonValueKind.String)
        {
            var raw = modProp.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, out var parsed))
            {
                modified = parsed;
            }
        }

        return new CloudItem
        {
            Path = path,
            Name = entry.TryGetProperty("Name", out var nameProp)
                ? nameProp.GetString() ?? Path.GetFileName(path)
                : Path.GetFileName(path),
            IsDirectory = entry.TryGetProperty("IsDir", out var dirProp) && dirProp.ValueKind == JsonValueKind.True,
            Size = entry.TryGetProperty("Size", out var sizeProp) && sizeProp.TryGetInt64(out var size) ? size : 0,
            ModifiedTime = modified,
            MimeType = entry.TryGetProperty("MimeType", out var mimeProp) ? mimeProp.GetString() : null,
            Hash = hashType is not null &&
                   entry.TryGetProperty("Hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object &&
                   hashes.TryGetProperty(hashType, out var hashProp) && hashProp.GetString() is { Length: > 0 } hash
                ? $"{hashType}:{hash}"
                : null,
        };
    }

    /// <summary>
    /// How an upload holds its file until it is sent: other programs may read
    /// it, rename it, delete it or save over it from another file (Nextcloud
    /// opens it so too, and rclone itself shares everything), but not write
    /// into it. An upload is refused while a program has it open for writing.
    /// </summary>
    public const FileShare UploadSharing = FileShare.Read | FileShare.Delete;

    /// <summary>
    /// Uploads a local file over whatever the server has at that path. With
    /// rclone's copy of one file (<c>operations/copyfile</c>) where rclone can
    /// read it itself: rclone then knows its size, so it makes no temporary
    /// copy first on servers that cannot take a stream, tries again after a
    /// lost connection, and keeps the file's time where the server does. An
    /// rclone on another PC is sent the bytes instead (<c>operations/uploadfile</c>).
    /// Until it is sent the file is held open (<see cref="UploadSharing"/>), so
    /// what is sent is the version it was opened at, renamed or deleted
    /// meanwhile or not. What arrived is the caller's to compare: rclone's own
    /// check deletes the file from the server if it differs, whoever wrote
    /// what is there.
    /// </summary>
    /// <param name="group">What <see cref="GetUploadProgressAsync"/> names this upload.</param>
    /// <param name="opened">
    /// Told the version that is sent, the file as it was opened, before it
    /// goes: an upload that fails may have reached the server all the same.
    /// </param>
    /// <exception cref="LocalFileGoneException">
    /// rclone's copy failed, and the file it was to read is no longer at its
    /// path: renamed, deleted or saved over between this open and rclone's own.
    /// </exception>
    public async Task UploadFileAsync(
        string fs,
        string remoteDirectory,
        string localFilePath,
        CancellationToken cancellationToken = default,
        string? group = null,
        Action<LocalFileVersion>? opened = null)
    {
        await using var file = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, UploadSharing);
        var sent = LocalFileVersion.Of(file.SafeFileHandle) ??
                   new LocalFileVersion(0, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
        opened?.Invoke(sent);
        if (await SeesLocalFilesAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await CopyFileAsync(fs, remoteDirectory.Trim('/'), localFilePath, group, cancellationToken).ConfigureAwait(false);
            }
            catch (UploadFailedException ex) when (!IsStillAt(localFilePath, sent))
            {
                // rclone opens the file by its path, a moment after this open:
                // whatever it says (not found; or the file is being updated,
                // when saved over between its look and its open), the change
                // made here is what the next sync sends.
                throw new LocalFileGoneException(
                    $"'{Path.GetFileName(localFilePath)}' was renamed, deleted or saved over before rclone read it: {ex.Message}", localFilePath, ex);
            }
        }
        else
        {
            await SendFileAsync(fs, remoteDirectory.Trim('/'), file, Path.GetFileName(localFilePath), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the file at a path is still the one opened: a rename keeps its id, a save over it does not.</summary>
    private static bool IsStillAt(string path, LocalFileVersion opened) =>
        LocalFileVersion.At(path) is { } there && (opened.FileId == 0 || there.FileId == opened.FileId);

    /// <summary>
    /// Whether this rclone reads the files of this PC: one that runs on
    /// another PC (or in a container) is reached the same way, over 127.0.0.1
    /// too, and the same path there can be another file. So it is asked for a
    /// file just made here, under a name nothing else has. Asked until it
    /// says: an error may only be of the moment.
    /// </summary>
    public async Task<bool> SeesLocalFilesAsync(CancellationToken cancellationToken = default)
    {
        if (_seesLocalFiles is { } known)
        {
            return known;
        }

        var folder = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var name = $"opencfdrive-{Guid.NewGuid():N}.tmp";
        FileStream marker;
        try
        {
            marker = new FileStream(
                Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // cannot ask now: sent through it, which always works
        }

        await using var made = marker;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs = LocalFolder(folder), remote = name }), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return false; // it did not say: sent through it, and asked again for the next
        }

        using var doc = JsonDocument.Parse(body);
        var sees = doc.RootElement.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object;
        _seesLocalFiles = sees;
        return sees;
    }

    /// <summary>
    /// A folder of this PC as rclone takes a remote: names as they are on
    /// disk. rclone's own encoding for Windows takes a full-width ？ or ： for
    /// the ? or : that Windows does not allow.
    /// </summary>
    private static object LocalFolder(string path) =>
        new Dictionary<string, string> { ["type"] = "local", ["encoding"] = "Raw", ["_root"] = path };

    private async Task CopyFileAsync(string fs, string remoteDirectory, string localFilePath, string? group, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(localFilePath);
        var name = Path.GetFileName(path);
        var inPlace = _sendsInPlace;
        var payload = new
        {
            srcFs = LocalFolder(Path.GetDirectoryName(path)!),
            srcRemote = name,
            dstFs = fs,
            dstRemote = remoteDirectory.Length == 0 ? name : $"{remoteDirectory}/{name}",

            // The caller has compared the file with the server's: it is sent
            // whatever its size and time, without asking for the server's
            // again. And without rclone's check of what arrived (IgnoreSize,
            // IgnoreChecksum). Once (LowLevelRetries): sent again by itself it
            // would go over whatever another PC has put there meanwhile.
            // Not in place: where the remote can rename (SFTP, FTP, SMB, a
            // local disk), rclone sends it under a temporary name and renames
            // it at the end, as rclone mount does, so an upload broken off
            // leaves the server's file whole; sent in place, it left the file
            // cut short, and the server's version was lost. Meanwhile a
            // listing shows the temporary name, as to any rclone client.
            // In place all the same where the server refuses that rename.
            _config = new { IgnoreTimes = true, NoCheckDest = true, Inplace = inPlace, IgnoreSize = true, IgnoreChecksum = true, LowLevelRetries = 1 },
            _group = group ?? "opencfdrive",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/copyfile")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await SendWhileAliveAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            await ThrowIfFailedAsync(response, "operations/copyfile", cancellationToken).ConfigureAwait(false);
        }
        catch (UploadFailedException ex)
        {
            _sendsInPlace = !inPlace && RefusedRename().IsMatch(ex.Message);
            if (_sendsInPlace)
            {
                // Not taken, so not lost either, but goes again as one lost
                // does: once the caller has looked at the server, and in place.
                throw new UploadFailedException(ex.Message, answered: false);
            }

            throw;
        }
    }

    /// <summary>
    /// Some servers take a file but do not rename it over another: Windows'
    /// FTP server (IIS) unless it is set to, or an account that may not
    /// rename at all. No edit would ever reach such a server under a
    /// temporary name, so files are sent in place from then on, until one
    /// fails that way too.
    /// </summary>
    private volatile bool _sendsInPlace;

    // The server's answer to rclone's rename, not a connection lost at it.
    [System.Text.RegularExpressions.GeneratedRegex(@"\bRename failed: (5\d\d |sftp: |permission denied)")]
    private static partial System.Text.RegularExpressions.Regex RefusedRename();

    /// <summary>How many times in a row rclone may not say that it is there.</summary>
    private const int MissedAnswers = 5;

    /// <summary>
    /// An upload's request, for as long as it takes, but only while rclone is
    /// there: an rclone that hangs, or whose PC is gone, never answers, and
    /// nothing else would be synced again.
    /// </summary>
    private async Task<HttpResponseMessage> SendWhileAliveAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var interval = new PeriodicTimer(_aliveInterval);
        var upload = _uploads.SendAsync(request, gone.Token);
        var missed = 0;
        while (true)
        {
            var tick = interval.WaitForNextTickAsync(CancellationToken.None).AsTask();
            if (await Task.WhenAny(upload, tick).ConfigureAwait(false) == upload)
            {
                return await upload.ConfigureAwait(false);
            }

            missed = await IsAliveAsync(cancellationToken).ConfigureAwait(false) ? 0 : missed + 1;
            if (missed == MissedAnswers && !upload.IsCompleted)
            {
                await gone.CancelAsync().ConfigureAwait(false);
                await upload.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
                throw new HttpRequestException("rclone does not answer any more");
            }
        }
    }

    private async Task<bool> IsAliveAsync(CancellationToken cancellationToken)
    {
        using var inTime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        inTime.CancelAfter(_aliveInterval);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/rc/noop")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };

        try
        {
            // Whatever it answers, it is there.
            using var response = await _httpClient.SendAsync(request, inTime.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// How far each upload under way is, by its group (rclone's
    /// <c>core/stats</c>; it asks the server nothing). Those sent as a stream
    /// have none: rclone does not say what of it was really sent.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, (long Bytes, double Speed)>> GetUploadProgressAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/core/stats")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var progress = new Dictionary<string, (long, double)>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("transferring", out var transferring) && transferring.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in transferring.EnumerateArray())
            {
                if (item.TryGetProperty("group", out var group) && group.GetString() is { Length: > 0 } name &&
                    item.TryGetProperty("bytes", out var bytes) && bytes.TryGetInt64(out var sent))
                {
                    progress[name] = (sent, item.TryGetProperty("speed", out var speed) && speed.TryGetDouble(out var rate) ? rate : 0);
                }
            }
        }

        return progress;
    }

    private async Task SendFileAsync(string fs, string remoteDirectory, Stream file, string name, CancellationToken cancellationToken)
    {
        var url = $"{_rcUrl}/operations/uploadfile?fs={Uri.EscapeDataString(fs)}&remote={Uri.EscapeDataString(remoteDirectory)}";
        using var form = new MultipartFormDataContent();
        var fileContent = new StreamContent(file);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", name);

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        using var response = await SendWhileAliveAsync(request, cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, "operations/uploadfile", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string command, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var error = ErrorOf(body);
            throw new UploadFailedException($"{command} failed ({(int)response.StatusCode}): {error}", answered: StatusLine().IsMatch(error));
        }
    }

    // A server's answer as rclone quotes it: "413 Request Entity Too Large".
    [System.Text.RegularExpressions.GeneratedRegex(@"\b[45]\d\d [A-Z][a-z]")]
    private static partial System.Text.RegularExpressions.Regex StatusLine();

    /// <summary>
    /// rclone's answer to a failed call with only its error: it repeats the
    /// whole request too, and the text is shown to the user (the file's state
    /// in Explorer).
    /// </summary>
    internal static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } text)
            {
                return JsonSerializer.Serialize(new { error = text }, ErrorJson);
            }
        }
        catch (JsonException)
        {
            // Not rclone's own answer: as it is.
        }

        return body;
    }

    private static readonly JsonSerializerOptions ErrorJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task DeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default)
    {
        // The error body is what says "object not found"; TryDeleteFileAsync
        // needs it to treat a second delete of the same file as done.
        await PostAsync("operations/deletefile", new { fs, remote = remoteFile }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a remote object, treating "already gone" as success. Delete
    /// notifications are delivered by both cfapi and the filesystem watcher, so
    /// this has to be idempotent.
    /// </summary>
    public async Task<bool> TryDeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default)
    {
        try
        {
            await DeleteFileAsync(fs, remoteFile, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HttpRequestException ex) when (IsMissingObject(ex.Message))
        {
            return true;
        }
        catch (Exception ex) when (IsMissingObject(ex.Message))
        {
            return true;
        }
    }

    /// <summary>Moves/renames a remote object within the same remote.</summary>
    public async Task MoveFileAsync(
        string fs,
        string sourceRemote,
        string destinationRemote,
        CancellationToken cancellationToken = default)
    {
        // Where the server cannot move a file, rclone copies it there and
        // deletes it: a big file takes as long as its copy.
        var once = await AskingOnceAsync(fs, cancellationToken).ConfigureAwait(false);
        var payload = new
        {
            srcFs = once,
            srcRemote = sourceRemote,
            dstFs = once,
            dstRemote = destinationRemote,

            // What is moved goes over a file at its new name whatever that
            // file's size and time: the caller has looked at it. rclone
            // compares the two otherwise, and deletes the moved one if they
            // seem the same: by the size alone, on a server without hashes
            // that keeps no file's time (plain WebDAV).
            _config = new { IgnoreTimes = true },
        };

        await PostWhileAliveAsync("operations/movefile", payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the remote keeps and what costs extra to read
    /// (<c>operations/fsinfo</c>): its hashes, how exact its times are, and
    /// whether it keeps a folder with nothing in it (bucket stores such as S3
    /// only have folders as parts of file names).
    /// </summary>
    public async Task<RemoteCapabilities> GetCapabilitiesAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var (fs, _) = SplitRemote(remotePath);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/fsinfo")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { fs }), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return RemoteCapabilities.FromFsInfo(doc.RootElement);
    }

    /// <summary>
    /// A local file's hash of the given type (<c>operations/hashsumfile</c>),
    /// lowercase hex, or null if rclone has none for it. rclone makes every
    /// type it knows, a remote's own (QuickXorHash, Dropbox's) included, so a
    /// local file can be compared with any remote.
    /// </summary>
    public async Task<string?> HashLocalFileAsync(string localPath, string hashType, CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            fs = LocalFolder(Path.GetDirectoryName(Path.GetFullPath(localPath))!),
            remote = Path.GetFileName(localPath),
            hashType,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/hashsumfile")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"operations/hashsumfile failed ({(int)response.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("hash", out var hash) && hash.GetString() is { Length: > 0 } value
            ? value.ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Creates a folder and any missing parents (<c>operations/mkdir</c>); one
    /// that exists already is fine. Remotes without real folders (S3 without
    /// directory markers) accept it and keep nothing until a file is inside.
    /// </summary>
    public async Task MakeDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        await PostAsync("operations/mkdir", new { fs, remote = remoteDirectory }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Has rclone open its remotes anew (<c>fscache/clear</c>), and so forget
    /// the folder IDs it remembers. The server is asked nothing, and requests
    /// under way go on.
    /// </summary>
    public Task ForgetFolderIdsAsync(CancellationToken cancellationToken = default) =>
        PostAsync("fscache/clear", new { }, cancellationToken);

    /// <summary>
    /// Moves a whole directory within the same remote (<c>sync/move</c>). Uses the server's own
    /// directory move where it has one; otherwise rclone copies and deletes.
    /// </summary>
    public async Task MoveDirectoryAsync(string fs, string sourceRemote, string destinationRemote, CancellationToken cancellationToken = default)
    {
        var once = await AskingOnceAsync(fs, cancellationToken).ConfigureAwait(false);

        // Empty folders move too: a folder made here is on the server even
        // with nothing in it, and must stay there under its new name.
        await PostWhileAliveAsync(
            "sync/move",
            new
            {
                srcFs = AsFolderRoot(once + sourceRemote),
                dstFs = AsFolderRoot(once + destinationRemote),
                createEmptySrcDirs = true,
                deleteEmptySrcDirs = true,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The same remote, opened so that rclone asks a WebDAV server for a move
    /// once. rclone asks again by itself when the answer is lost, and the move
    /// is made by then: a server written in Go (rclone's own, Caddy's) first
    /// clears the new name for it, and only then finds nothing at the old one.
    /// The file or folder was lost, on the server and then here too. Asked
    /// once, the move fails, and the caller looks at what came of it.
    /// </summary>
    /// <remarks>
    /// The number of tries belongs to an opened remote, not to a request, and
    /// rclone opens one apart only for a setting of the remote's own: a
    /// description, which every kind has. A remote that wraps another (crypt,
    /// alias) is given the one it wraps like this. A rclone too old to know
    /// <c>override.</c> goes on asking again. What the remotes are is read
    /// from rclone's config for each move, which asks the server nothing:
    /// remembered, a wrapped remote that was changed since would have the move
    /// made where it pointed before.
    /// </remarks>
    private async Task<string> AskingOnceAsync(string fs, CancellationToken cancellationToken, int depth = 0)
    {
        if (RemoteName().Match(fs) is not { Success: true } match || depth == 8)
        {
            return fs;
        }

        var (name, path) = (match.Groups["name"].Value, match.Groups["path"].Value);
        var (type, wrapped) = await GetRemoteAsync(name, cancellationToken).ConfigureAwait(false);
        if (type == "webdav")
        {
            return $"{name},description=once,override.low_level_retries=1:{path}";
        }

        if (string.IsNullOrEmpty(wrapped))
        {
            return fs;
        }

        var once = await AskingOnceAsync(wrapped, cancellationToken, depth + 1).ConfigureAwait(false);
        return once == wrapped ? fs : $"{name},remote=\"{once.Replace("\"", "\"\"")}\":{path}";
    }

    // A remote by its name in rclone's config: "nas:folder". Not one with
    // settings of its own ("nas,x=y:"), nor a drive letter's path.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?<name>[^:,/\\""']{2,}|[^:,/\\""'A-Za-z]):(?<path>.*)$", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex RemoteName();

    /// <summary>A remote's kind, and the remote it wraps, if it does (<c>config/get</c>).</summary>
    private async Task<(string? Type, string? Wrapped)> GetRemoteAsync(string name, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/config/get")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { name }), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync("config/get", response, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        string? Setting(string key) => doc.RootElement.TryGetProperty(key, out var value) ? value.ToString() : null;
        return (Setting("type"), Setting("remote"));
    }

    /// <summary>
    /// A folder named as the root of an fs, with a trailing slash, which tells
    /// rclone it is a folder. Without it rclone opens the path by asking for it
    /// as a file first (WebDAV: a PROPFIND without the slash), which a server
    /// behind a TLS proxy can answer with a redirect to http://; rclone refuses
    /// that ("would send credentials in cleartext"), and nothing at that path
    /// worked. So requests send the remote's root as the fs and the path on its
    /// own, wherever rclone allows it; where a folder must be the root (a
    /// folder move, a remote's free space), it goes through this. A remote's
    /// root ("remote:") and a local path are left as they are.
    /// </summary>
    public static string AsFolderRoot(string fs)
    {
        var value = fs.Trim();
        var isLocalPath = (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/') ||
                          value.StartsWith(@"\\", StringComparison.Ordinal) ||
                          !value.Contains(':');
        return isLocalPath || value.EndsWith(':') || value.EndsWith('/') ? value : value + "/";
    }

    /// <summary>
    /// Deletes a directory with all that is in it (<c>operations/purge</c>): one
    /// request, or on a remote that cannot, file by file, so it has no time limit
    /// while rclone is there.
    /// </summary>
    public Task DeleteDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        // An empty path is the whole remote.
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteDirectory.Trim('/'), nameof(remoteDirectory));
        return PostWhileAliveAsync("operations/purge", new { fs, remote = remoteDirectory }, cancellationToken);
    }

    /// <summary>
    /// Removes empty directories at and below a path (<c>operations/rmdirs</c>).
    /// A directory that still holds files is left alone, so this never
    /// deletes anything the client has not seen. Missing paths are fine.
    /// </summary>
    public async Task RemoveEmptyDirectoriesAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            await PostAsync("operations/rmdirs", new { fs, remote = remoteDirectory, leaveRoot = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Best effort: missing, not a directory, or not empty all mean
            // there is nothing more to remove.
        }
    }

    /// <summary>
    /// A request that can take long, a move: a server that cannot move a
    /// folder at once (S3 and the like) has it copied and deleted file by
    /// file. It has no time limit while rclone is there, as an upload; with
    /// one, a big folder's move was cut off every time, and half done.
    /// </summary>
    private async Task PostWhileAliveAsync(string command, object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/{command}")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await SendWhileAliveAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new RcloneFailedException($"{command} failed ({(int)response.StatusCode}): {ErrorOf(body)}");
        }
    }

    private async Task PostAsync(string command, object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/{command}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new RcloneFailedException($"{command} failed ({(int)response.StatusCode}): {ErrorOf(body)}");
        }
    }

    /// <summary>
    /// A failed look at the server, with what rclone says of it: that it
    /// cannot be reached is only told there (see <see cref="CloudFiles.ServerConnection.IsUnreachable"/>).
    /// </summary>
    private static async Task EnsureSuccessAsync(string command, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"{command} failed ({(int)response.StatusCode}): {ErrorOf(body)}", null, response.StatusCode);
        }
    }

    private static bool IsMissingObject(string message) =>
        message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("object not found", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("directory not found", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _httpClient.Dispose();
        _uploads.Dispose();
    }
}

/// <summary>
/// A file to upload that is no longer at its path: renamed, deleted or saved
/// over here before rclone read it. That change was made here, and the next
/// sync sends it (Nextcloud's "File Removed (start upload)").
/// </summary>
public sealed class LocalFileGoneException(string message, string fileName, Exception inner)
    : FileNotFoundException(message, fileName, inner);

/// <summary>A change that rclone answered it could not make on the server.</summary>
public class RcloneFailedException(string message) : InvalidOperationException(message);

/// <summary>An upload that rclone could not make.</summary>
/// <param name="answered">The server answered, and did not take it; else it was lost on its way.</param>
public sealed class UploadFailedException(string message, bool answered) : RcloneFailedException(message)
{
    public bool Answered { get; } = answered;
}
