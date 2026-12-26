using System.Collections.Concurrent;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>Runs a test whose awaits all go on in one thread, as the app's do in its UI thread.</summary>
internal static class OneThread
{
    public static void Run(Func<Task> test)
    {
        using var queue = new BlockingCollection<(SendOrPostCallback Call, object? State)>();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Context(queue));
        try
        {
            var run = test();
            _ = run.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (call, state) in queue.GetConsumingEnumerable())
            {
                call(state);
            }

            run.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private sealed class Context(BlockingCollection<(SendOrPostCallback, object?)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // The test is over.
            }
        }
    }
}
