using System.Diagnostics;
using OpenCfDrive.App;

namespace OpenCfDrive.Tests;

/// <summary>
/// When the app starts a sync service that ended again: after a crash, not
/// after a stop someone asked for, and at most three times an hour.
/// </summary>
public sealed class ServiceRestartsTests
{
    private static readonly DateTime Noon = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0xC0000374u)] // heap corruption
    [InlineData(0xC0000005u)] // access violation
    [InlineData(0xC0000409u)] // security check failure
    [InlineData(0xC00000FDu)] // stack overflow
    [InlineData(0xC0000602u)] // fail-fast
    [InlineData(0xE0434352u)] // a .NET exception nothing caught
    [InlineData(0x80131506u)] // the .NET runtime's own fatal error
    public void ACrash_IsStartedAgain(uint exitCode)
    {
        Assert.True(ServiceRestarts.IsCrash(unchecked((int)exitCode)));
    }

    [Theory]
    [InlineData(0)] // stopped as asked
    [InlineData(1)] // could not start, or ended by taskkill /F
    [InlineData(-1)] // ended by Process.Kill
    [InlineData(unchecked((int)0xC000013A))] // Ctrl+C, or Windows signing out or shutting down
    public void AStop_IsNotStartedAgain(int exitCode)
    {
        Assert.False(ServiceRestarts.IsCrash(exitCode));
    }

    /// <summary>
    /// The app's Stop ends a service that does not answer with
    /// Process.Kill, and so does the installer's <c>--stop</c>: that is no crash.
    /// </summary>
    [Fact]
    public void AProcessEndedByKill_DidNotCrash()
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            // It waits for commands on its input.
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        process.Kill();
        process.WaitForExit();

        Assert.Equal(-1, process.ExitCode);
        Assert.False(ServiceRestarts.IsCrash(process.ExitCode));
    }

    [Fact]
    public void ThreeRestartsAnHour_ThenNoMore_UntilTheFirstIsAnHourOld()
    {
        var restarts = new ServiceRestarts();

        Assert.True(restarts.TryRestart(Noon));
        Assert.True(restarts.TryRestart(Noon.AddMinutes(10)));
        Assert.True(restarts.TryRestart(Noon.AddMinutes(20)));
        Assert.False(restarts.TryRestart(Noon.AddMinutes(30)));
        Assert.False(restarts.TryRestart(Noon.AddMinutes(59)));

        // A refused one does not count; the first is an hour old now.
        Assert.True(restarts.TryRestart(Noon.AddMinutes(60)));
        Assert.False(restarts.TryRestart(Noon.AddMinutes(65)));
    }

    [Fact]
    public void ACrashIsDescribed_ByItsCode_AndWhatItMeans()
    {
        Assert.Equal("0xC0000374, heap corruption", ServiceRestarts.Describe(unchecked((int)0xC0000374)));
        Assert.Equal("0xE0434352, unhandled .NET exception", ServiceRestarts.Describe(unchecked((int)0xE0434352)));
        Assert.Equal("0xC0000135", ServiceRestarts.Describe(unchecked((int)0xC0000135)));
    }
}
