namespace OpenCfDrive.Core.Services;

/// <summary>
/// The server has another version of a file than the one being read: its
/// size there is not the size the reader expects (see
/// <see cref="RcloneServeClient.OpenRangeAsync"/>). None of its bytes were
/// read. Not a network failure: the server answered.
/// </summary>
public sealed class ServerFileChangedException(string remotePath, long expectedSize, long serverSize)
    : IOException(
        $"the server has another version of it now ({serverSize} bytes, not {expectedSize}); " +
        "it can be opened once its folder is listed again")
{
    /// <summary>The file's server path, as it was asked for.</summary>
    public string RemotePath { get; } = remotePath;

    /// <summary>The size of the version the reader expected.</summary>
    public long ExpectedSize { get; } = expectedSize;

    /// <summary>The size the file has on the server now.</summary>
    public long ServerSize { get; } = serverSize;
}
