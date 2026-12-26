using OpenCfDrive.App;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>The app, as far as its drives need it: keeps what it is told.</summary>
internal sealed class DriveHost : IDriveHost
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly List<(Func<bool> Is, TaskCompletionSource Done)> _waiting = [];

    /// <summary>The titles of the notifications.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>What the user was told of something they asked for.</summary>
    public List<string> Problems { get; } = [];

    public List<string> Logged { get; } = [];

    /// <summary>What was under way with a drive, and null once it was over, in order.</summary>
    public List<(Drive Drive, string? What)> Doing { get; } = [];

    /// <summary>How often it was told that the settings have other drives.</summary>
    public int Changes { get; private set; }

    public bool WindowOpen => false;

    public string Called(Drive drive) => drive.Name;

    public void DriveChanged(Drive drive, bool pulse)
    {
        if (Doing.LastOrDefault(d => d.Drive == drive).What != drive.Doing)
        {
            Doing.Add((drive, drive.Doing));
        }

        // One that runs and does not answer yet is asked again, as the
        // app does every few seconds.
        if (drive is { Busy: false, Latest: { Running: true, Status: null } })
        {
            _ = drive.RefreshAsync();
        }

        Look();
    }

    public void DrivesChanged()
    {
        Changes++;
        Look();
    }

    public void Warn(Drive? drive, string title, string text) => Look(Warnings, title);

    public void WentOffline(Drive drive, string why) => Look(Warnings, $"{drive.Name}: Offline");

    public void ShowProblem(string problem, Drive drive) => Look(Problems, $"{drive.Name}: {problem}");

    public void Log(string message) => Look(Logged, message);

    public void Open(string target)
    {
    }

    /// <summary>Once what the drives tell makes it so.</summary>
    public Task UntilAsync(Func<bool> condition)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.Add((condition, done));
        Look();
        return done.Task.WaitAsync(Patience);
    }

    private void Look<T>(List<T> list, T item)
    {
        list.Add(item);
        Look();
    }

    private void Look()
    {
        foreach (var (_, done) in _waiting.Where(w => w.Is()).ToList())
        {
            done.TrySetResult();
        }
    }
}
