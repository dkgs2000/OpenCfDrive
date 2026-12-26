using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>When a file whose upload failed is sent again. The clock is set by hand.</summary>
public sealed class UploadRetriesTests
{
    private const string File = @"C:\drive\a.txt";
    private readonly Clock _clock = new();

    private UploadRetries New() => new(_clock);

    private static string[] Due(UploadRetries retries) => retries.Due().Select(r => r.LocalPath).ToArray();

    [Fact]
    public void TheWaits_GrowFiveTimes_UpToADay()
    {
        var retries = New();
        var waits = Enumerable.Range(0, 8).Select(_ => retries.Failed(File, "the server said no").Retry.Wait.TotalSeconds);

        Assert.Equal([25, 125, 625, 3125, 15625, 78125, 86400, 86400], waits);
    }

    [Fact]
    public void AFile_IsDueOnceItsWaitIsOver()
    {
        var retries = New();
        retries.Failed(File, "no");

        _clock.Advance(TimeSpan.FromSeconds(24));
        Assert.Empty(Due(retries));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([File], Due(retries));

        retries.Forget(File.ToUpperInvariant());
        Assert.Empty(Due(retries));
    }

    [Theory]
    [InlineData("unchunked simple update failed: Payload Too Large: 413 Payload Too Large")]
    [InlineData("<title>413 Request Entity Too Large</title>")]
    [InlineData("415 Unsupported Media Type")]
    public void WhatTheServerWillNotTake_WaitsADay(string message) =>
        Assert.Equal(TimeSpan.FromDays(1), New().Failed(File, message).Retry.Wait);

    [Theory]
    [InlineData("could not send 'report 413.txt'")]
    [InlineData("Put \"http://127.0.0.1:41300/413 Payload.txt\": no")]
    public void ANumberInAName_IsNotTheServersAnswer(string message) =>
        Assert.Equal(UploadRetries.First, New().Failed(File, message).Retry.Wait);

    /// <summary>What a rename or delete is given up for: only the server's own words, never a file's name or another failure.</summary>
    [Theory]
    [InlineData("""operations/deletefile failed (500): {"error":"Forbidden: 403 Forbidden"}""", true)]
    [InlineData("AccessDenied: Access Denied. status code: 403, request id: 1", true)]
    [InlineData("sftp: \"Permission denied\" (SSH_FX_PERMISSION_DENIED)", true)]
    [InlineData("423 Locked", false)]
    [InlineData("could not move '403.txt': 502 Bad Gateway", false)]
    public void WhatTheServerDoesNotAllow_IsToldFromWhatFails(string message, bool forbidden) =>
        Assert.Equal(forbidden, UploadRetries.IsForbidden(message));

    [Fact]
    public void WhatTheServerForbids_WaitsAnHourAtMost()
    {
        var retries = New();
        var waits = Enumerable.Range(0, 6).Select(_ => retries.Failed(File, "403 Forbidden").Retry.Wait.TotalSeconds);

        Assert.Equal([25, 125, 625, 3125, 3600, 3600], waits);
    }

    [Fact]
    public void TheUserIsToldOnce_AndAgainForAnotherReason()
    {
        var retries = New();

        Assert.True(retries.Failed(File, "one reason").New);
        Assert.False(retries.Failed(File, "one reason").New);
        Assert.True(retries.Failed(File, "another reason").New);
        retries.Forget(File);
        Assert.True(retries.Failed(File, "another reason").New);
    }

    /// <summary>Only a file whose next try is a day away is worth a notification, and one for each reason.</summary>
    [Fact]
    public void WhatTheServerWillNotTake_IsGivenUpAtOnce_AndToldOnceForEachReason()
    {
        const string tooLarge = "413 Payload Too Large";
        var retries = New();

        Assert.True(retries.Failed(File, tooLarge).GivenUp);
        Assert.False(retries.Failed(File, tooLarge).GivenUp);
        retries.MakeAllDue(); // the user knows: Sync now is not a new reason
        Assert.False(retries.Failed(File, tooLarge).GivenUp);

        Assert.True(retries.Failed(File, "415 Unsupported Media Type").GivenUp);
        retries.Forget(File);
        Assert.True(retries.Failed(File, tooLarge).GivenUp);
    }

    [Fact]
    public void WhatKeepsFailing_IsGivenUpAfterADay()
    {
        var retries = New();

        Assert.Equal(
            [false, false, false, false, false, false, true, false],
            Enumerable.Range(0, 8).Select(_ => retries.Failed(File, "507 Insufficient Storage").GivenUp));
    }

    /// <summary>Asked again every hour, as it is often a firewall that lets it through some time: told once a day has gone by.</summary>
    [Fact]
    public void WhatTheServerForbids_IsGivenUpADayAfterTheChange()
    {
        var retries = New();
        var changed = _clock.GetUtcNow();
        var told = new List<TimeSpan>();
        for (var i = 0; i < 60; i++)
        {
            var (retry, _, givenUp) = retries.Failed(File, "403 Forbidden", changed);
            if (givenUp)
            {
                told.Add(_clock.GetUtcNow() - changed);
            }

            _clock.Advance(retry.Wait);
        }

        Assert.InRange(Assert.Single(told), TimeSpan.FromHours(24), TimeSpan.FromHours(25));
    }

    /// <summary>S3 gives each request an id of its own, which is no new reason to tell of.</summary>
    [Fact]
    public void TheSameFailure_WithAnotherRequestId_IsToldOnce()
    {
        var retries = New();
        var changed = _clock.GetUtcNow() - TimeSpan.FromHours(25);

        Assert.Equal(
            [false, false, true, false, false, false],
            Enumerable.Range(0, 6).Select(i => retries.Failed(
                File, $$"""{"error": "operation error S3: PutObject, https response error StatusCode: 403, RequestID: {{i}}A2F9, HostID: vPnk{{i}}/a=, api error AccessDenied: Access Denied"}""", changed).GivenUp));
    }

    /// <summary>
    /// The PC is off every night, and each start begins with short waits: how
    /// long the file has waited tells. Not at its first failure: one moved
    /// here has an old date, and most of those go at the next try.
    /// </summary>
    [Fact]
    public void AFileChangedADayAgo_IsGivenUpOnceItFailsThreeTimesInARow()
    {
        var retries = New();
        var changed = _clock.GetUtcNow() - TimeSpan.FromHours(25);

        Assert.Equal(
            [false, false, true, false, false],
            Enumerable.Range(0, 5).Select(_ => retries.Failed(File, "507 Insufficient Storage", changed).GivenUp));
    }

    [Fact]
    public void AFileOpenElsewhere_IsDueAtEveryRun_AndThenWaitsFromTheStart()
    {
        var retries = New();

        Assert.True(retries.InUse(File));
        Assert.False(retries.InUse(File));
        Assert.True(Assert.Single(retries.Due()).InUse);
        Assert.Equal(1, retries.HeldOpen);

        var (retry, isNew, _) = retries.Failed(File, "no");
        Assert.Equal((UploadRetries.First, true), (retry.Wait, isNew));
    }

    [Fact]
    public void SyncNow_MakesAllDue_AndTheWaitsStartAgain()
    {
        var retries = New();
        for (var i = 0; i < 5; i++)
        {
            retries.Failed(File, "no");
        }

        retries.MakeAllDue();

        Assert.Equal([File], Due(retries));
        Assert.Equal(UploadRetries.First, retries.Failed(File, "no").Retry.Wait);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan time) => _now += time;
    }
}
