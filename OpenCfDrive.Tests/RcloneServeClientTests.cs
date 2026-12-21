using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// A read of a file's bytes can be held to one version. rclone tells what
/// it serves with every answer: the size the file has now (the total of
/// Content-Range, or Content-Length without a range) and its time
/// (Last-Modified). A reader's check is told both before any byte is read,
/// and one it refuses is not read at all.
/// </summary>
public sealed class RcloneServeClientTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 1, 10, 20, 30, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCheck_IsToldTheSizeThereNow_AndItsTime(bool serverIgnoresRange)
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "new and longer"u8.ToArray(), ignoreRange: serverIgnoresRange, lastModified: Time);
        using var serve = new RcloneServeClient(server.Url, "e2e:");
        ServedVersion? told = null;

        await using var stream = await serve.OpenRangeAsync("a.txt", 2, 3, check: served => told = served);
        using var reader = new StreamReader(stream);

        Assert.Equal(new ServedVersion(14, Time), told);
        Assert.Equal("w a", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task AnAnswerWithoutATime_IsToldAsUnknown()
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "abc"u8.ToArray());
        using var serve = new RcloneServeClient(server.Url, "e2e:");
        ServedVersion? told = null;

        await using var stream = await serve.OpenRangeAsync("a.txt", 0, 3, check: served => told = served);

        Assert.Equal(new ServedVersion(3, null), told);
    }

    [Fact]
    public async Task AVersionTheCheckRefuses_IsNotRead()
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "new and longer"u8.ToArray(), lastModified: Time);
        using var serve = new RcloneServeClient(server.Url, "e2e:");
        var refused = new ServerFileChangedException("a.txt", 3, null, new ServedVersion(14, Time));

        var thrown = await Assert.ThrowsAsync<ServerFileChangedException>(
            () => serve.OpenRangeAsync("a.txt", 0, 3, check: _ => throw refused));

        Assert.Same(refused, thrown);
        Assert.Equal(0, serve.BytesFetched);
    }

    /// <summary>A reader that takes whatever version is there has no check, and gets it.</summary>
    [Fact]
    public async Task WithoutACheck_WhatIsThereIsRead()
    {
        using var server = new OneByteServer(() => Task.CompletedTask, body: "new and longer"u8.ToArray());
        using var serve = new RcloneServeClient(server.Url, "e2e:");

        await using var stream = await serve.OpenRangeAsync("a.txt", 0, 3);
        using var reader = new StreamReader(stream);

        Assert.Equal("new", await reader.ReadToEndAsync());
    }
}
