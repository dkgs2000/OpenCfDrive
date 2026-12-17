using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// What Explorer tells of its windows. Opens one, on two plain folders, so it
/// runs on CI, and here only when asked to (OPENCFDRIVE_TEST_EXPLORER=1). The
/// E2E's S42 has the same for folders of the drive.
/// </summary>
public sealed class ExplorerWindowsContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("opencfdrive-windows").FullName;
    private readonly Channel<(string Folder, bool Refreshed)> _told = Channel.CreateUnbounded<(string, bool)>();
    private readonly ExplorerWindows _windows = new();

    [SkippableFact]
    public async Task AWindow_TellsThatItIsOpened_Refreshed_GoesToAnotherFolder_AndIsClosed()
    {
        Skip.If(
            Environment.GetEnvironmentVariable("CI") is null && Environment.GetEnvironmentVariable("OPENCFDRIVE_TEST_EXPLORER") is null,
            "It opens an Explorer window: only on CI, or with OPENCFDRIVE_TEST_EXPLORER=1.");
        Skip.If(Process.GetProcessesByName("explorer").Length == 0, "Explorer is not running.");

        // Names a URL writes differently.
        var first = Directory.CreateDirectory(Path.Combine(_root, "50% of #1 + ü")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        _windows.Shown += (folder, refreshed) =>
        {
            if (folder.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            {
                _told.Writer.TryWrite((folder, refreshed));
            }
        };
        _windows.Find();

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{first}\"") { UseShellExecute = false })!.Dispose();
        await ToldAsync(first, refreshed: false);
        Assert.Contains(first, _windows.Folders);

        var window = WindowOn(first);
        Call(window, "Refresh");
        await ToldAsync(first, refreshed: true);

        Call(window, "Navigate2", second);
        await ToldAsync(second, refreshed: false);
        Assert.Contains(second, _windows.Folders);
        Assert.DoesNotContain(first, _windows.Folders);
        Call(window, "Refresh");
        await ToldAsync(second, refreshed: true);

        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _windows.Found += () =>
        {
            if (!_windows.Folders.Contains(second))
            {
                gone.TrySetResult();
            }
        };
        Call(window, "Quit");
        await gone.Task.WaitAsync(Timeout);
    }

    /// <summary>Reads on past what is told twice.</summary>
    private async Task ToldAsync(string folder, bool refreshed)
    {
        using var limit = new CancellationTokenSource(Timeout);
        while (await _told.Reader.ReadAsync(limit.Token) != (folder, refreshed))
        {
        }
    }

    /// <summary>The window, through the interface scripts use.</summary>
    private static object WindowOn(string folder)
    {
        var shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        var windows = Call(shell, "Windows")!;
        for (var i = 0; i < (int)Get(windows, "Count")!; i++)
        {
            if (Call(windows, "Item", i) is { } window &&
                Get(Get(Get(Get(window, "Document"), "Folder"), "Self"), "Path") is string path &&
                string.Equals(path, folder, StringComparison.OrdinalIgnoreCase))
            {
                return window;
            }
        }

        throw new InvalidOperationException($"No window on {folder}.");
    }

    private static object? Call(object target, string method, params object[] arguments) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, arguments);

    private static object? Get(object? target, string property) =>
        target?.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null);

    public void Dispose()
    {
        _windows.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Explorer may still have it open.
        }
    }
}
