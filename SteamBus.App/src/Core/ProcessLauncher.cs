using System.Collections.Concurrent;
using System.Diagnostics;

// Starts processes from one thread that lives as long as SteamBus.
// Linux sends a child's PR_SET_PDEATHSIG signal when the *thread* that started it exits, and
// the thread pool retires idle threads: Steam under `bwrap --die-with-parent` got SIGKILL that way.
public static class ProcessLauncher
{
    private static readonly BlockingCollection<(Process process, TaskCompletionSource<bool> started)> requests = new();

    static ProcessLauncher()
    {
        new Thread(Run) { IsBackground = true, Name = "process-launcher" }.Start();
    }

    private static void Run()
    {
        foreach (var (process, started) in requests.GetConsumingEnumerable())
        {
            try
            {
                started.SetResult(process.Start());
            }
            catch (Exception exception)
            {
                started.SetException(exception);
            }
        }
    }

    // Process.Start on the launcher thread; throws what it throws
    public static bool Start(Process process)
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests.Add((process, started));
        return started.Task.GetAwaiter().GetResult();
    }
}
