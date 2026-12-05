using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.App;

namespace OpenCfDrive.Tests;

/// <summary>
/// How the app learns that the sync service ended, and with which exit code:
/// with real processes, ended the way a crash ends them (with an exception
/// code) or the way a stop does.
/// </summary>
public sealed class ServiceWatchTests : IDisposable
{
    private const uint HeapCorruption = 0xC0000374;
    private const uint AccessViolation = 0xC0000005;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    private readonly List<StreamWriter> _inputs = [];

    public void Dispose()
    {
        foreach (var input in _inputs)
        {
            input.Dispose();
        }
    }

    /// <summary>
    /// A program that runs until it is ended: it waits for commands on its
    /// input. The test keeps that open: letting go of the process would
    /// close it, and the program would end by itself.
    /// </summary>
    private Process StartProgram()
    {
        var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        _inputs.Add(process.StandardInput);
        return process;
    }

    /// <summary>Ends the process as a crash does, with an exception code, and waits until it has.</summary>
    private static void Crash(int processId, uint code)
    {
        using var process = Process.GetProcessById(processId);
        Assert.True(TerminateProcess(process.SafeHandle, code), $"TerminateProcess failed: {Marshal.GetLastWin32Error()}");
        process.WaitForExit();
    }

    private static (ServiceWatch Watch, ConcurrentQueue<int> Codes, SemaphoreSlim Told) Watch()
    {
        var watch = new ServiceWatch();
        var codes = new ConcurrentQueue<int>();
        var told = new SemaphoreSlim(0);
        watch.Ended += code =>
        {
            codes.Enqueue(code);
            told.Release();
        };
        return (watch, codes, told);
    }

    [Fact]
    public async Task AServiceThatCrashes_IsTold_WithItsExceptionCode()
    {
        var (watch, codes, told) = Watch();
        using (watch)
        {
            var program = StartProgram();
            var id = program.Id;
            watch.Follow(program);
            Assert.Equal(id, watch.ProcessId);

            Crash(id, HeapCorruption);

            Assert.True(await told.WaitAsync(Bound));
            Assert.Equal([unchecked((int)HeapCorruption)], codes);
            Assert.True(ServiceRestarts.IsCrash(codes.Single()));
            Assert.Equal(0, watch.ProcessId);
        }
    }

    [Fact]
    public async Task AServiceStopped_IsTold_AsNoCrash()
    {
        var (watch, codes, told) = Watch();
        using (watch)
        {
            var program = StartProgram();
            var id = program.Id;
            watch.Follow(program);

            using (var other = Process.GetProcessById(id))
            {
                other.Kill();
                other.WaitForExit();
            }

            Assert.True(await told.WaitAsync(Bound));
            Assert.Equal([-1], codes);
            Assert.False(ServiceRestarts.IsCrash(codes.Single()));
        }
    }

    /// <summary>The app may get hold of the service just after it ended: its end is still told.</summary>
    [Fact]
    public async Task AServiceThatEndedBeforeItWasFollowed_IsTold()
    {
        var (watch, codes, told) = Watch();
        using (watch)
        {
            var program = StartProgram();
            _ = program.SafeHandle; // held, as the app holds the service it started
            Crash(program.Id, HeapCorruption);

            watch.Follow(program);

            Assert.True(await told.WaitAsync(Bound));
            Assert.Equal([unchecked((int)HeapCorruption)], codes);
        }
    }

    /// <summary>Only the service followed now is told about: not one it followed before.</summary>
    [Fact]
    public async Task FollowingAnother_LetsGoOfTheOneBefore()
    {
        var (watch, codes, told) = Watch();
        using (watch)
        {
            var first = StartProgram();
            var firstId = first.Id;
            var second = StartProgram();
            var secondId = second.Id;
            watch.Follow(first);
            watch.Follow(second);
            Assert.Equal(secondId, watch.ProcessId);

            Crash(firstId, AccessViolation);
            Crash(secondId, HeapCorruption);

            Assert.True(await told.WaitAsync(Bound));
            Assert.Equal(unchecked((int)HeapCorruption), codes.First());
        }
    }
}
