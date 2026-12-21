using System.Globalization;

namespace OpenCfDrive.Core.Services;

/// <summary>
/// The server has another version of a file than the one being read: its
/// size there, or its time, is not that of the version the reader expects.
/// None of its bytes were read. Not a network failure: the server answered.
/// </summary>
public sealed class ServerFileChangedException(
    string remotePath,
    long expectedSize,
    DateTimeOffset? expectedModified,
    ServedVersion served)
    : IOException(Describe(expectedSize, expectedModified, served))
{
    /// <summary>The file's server path, as it was asked for.</summary>
    public string RemotePath { get; } = remotePath;

    /// <summary>The size of the version the reader expected.</summary>
    public long ExpectedSize { get; } = expectedSize;

    /// <summary>The server's time of the version the reader expected; null when unknown.</summary>
    public DateTimeOffset? ExpectedModified { get; } = expectedModified;

    /// <summary>What rclone said of the file it served.</summary>
    public ServedVersion Served { get; } = served;

    private static string Describe(long expectedSize, DateTimeOffset? expectedModified, ServedVersion served)
    {
        var (there, here) = served.Size is { } size && size != expectedSize
            ? ($"{size} bytes", $"{expectedSize}")
            : ($"last changed {Time(served.Modified)}", Time(expectedModified));
        return $"the server has another version of it now ({there} there, {here} here); " +
               "it can be opened once its folder is listed again";
    }

    private static string Time(DateTimeOffset? time) =>
        time is { } value ? value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : "unknown";
}
