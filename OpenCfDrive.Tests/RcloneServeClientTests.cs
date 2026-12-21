using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// A read of a file's bytes can be held to the version the reader knows.
/// rclone tells the size the file has now with every answer (the total of
/// Content-Range, or Content-Length without a range), and a file of another
/// size there fails before any of its bytes are read. Without that, a file
/// that grew on the server since its folder was listed was handed to Windows
/// cut to its old size, as if it were the whole file.
/// </summary>
public sealed class RcloneServeClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileThatGrewThere_FailsBeforeAnyByteIsRead(bool serverIgnoresRange)
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "new and longer"u8.ToArray(), ignoreRange: serverIgnoresRange);
        using var serve = new RcloneServeClient(server.Url, "e2e:");

        var changed = await Assert.ThrowsAsync<ServerFileChangedException>(
            () => serve.OpenRangeAsync("a.txt", 0, 3, expectedSize: 3));

        Assert.Equal(("a.txt", 3L, 14L), (changed.RemotePath, changed.ExpectedSize, changed.ServerSize));
        Assert.Equal(0, serve.BytesFetched);
    }

    /// <summary>A shorter one too, which was only caught once its bytes ran out.</summary>
    [Fact]
    public async Task AFileThatShrankThere_FailsBeforeAnyByteIsRead()
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "ab"u8.ToArray());
        using var serve = new RcloneServeClient(server.Url, "e2e:");

        var changed = await Assert.ThrowsAsync<ServerFileChangedException>(
            () => serve.OpenRangeAsync("a.txt", 0, 3, expectedSize: 3));

        Assert.Equal(2, changed.ServerSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSizeExpected_IsRead(bool serverIgnoresRange)
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "abcdef"u8.ToArray(), ignoreRange: serverIgnoresRange);
        using var serve = new RcloneServeClient(server.Url, "e2e:");

        await using var stream = await serve.OpenRangeAsync("a.txt", 2, 3, expectedSize: 6);
        using var reader = new StreamReader(stream);

        Assert.Equal("cde", await reader.ReadToEndAsync());
    }

    /// <summary>A reader that takes whatever version is there asks for no size, and gets it.</summary>
    [Fact]
    public async Task WithoutAnExpectedSize_WhatIsThereIsRead()
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "new and longer"u8.ToArray());
        using var serve = new RcloneServeClient(server.Url, "e2e:");

        await using var stream = await serve.OpenRangeAsync("a.txt", 0, 3);
        using var reader = new StreamReader(stream);

        Assert.Equal("new", await reader.ReadToEndAsync());
    }
}
