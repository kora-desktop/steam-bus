using System.Diagnostics;

public static class ProcessUtils
{
    public static void KillProcessById(List<int> processIds)
    {
        foreach (var processId in processIds)
            KillProcessById(processId);
    }

    public static void KillProcessById(int processId)
    {
        try
        {
            // Get the process by ID
            Process process = Process.GetProcessById(processId);

            // Kill the process
            process.Kill(true);

            Console.WriteLine($"Successfully killed process with ID: {processId}");
        }
        catch (ArgumentException)
        {
            Console.WriteLine($"No process with ID {processId} found.");
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine($"The process with ID {processId} has already exited.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.WriteLine($"Access denied when attempting to kill process {processId}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to kill process with ID {processId}: {ex.Message}");
        }
    }

    public static async Task TerminateProcessesGracefullyAsync(Process[] processes, TimeSpan timeout)
    {
        // Try to close gracefully
        Console.WriteLine($"Attempting to gracefully terminate {processes.Length} processes");

        foreach (var process in processes)
            ProcessCloseMainWindow(process);

        // Wait for the process to exit within the timeout
        foreach (var process in processes)
        {
            using (var cts = new CancellationTokenSource(timeout))
            {
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                    Console.WriteLine($"Process with ID {process.Id} terminated gracefully.");
                }
                catch (OperationCanceledException)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                    Console.WriteLine($"Process with ID {process.Id} killed.");
                }
            }
        }
    }

    public static void TerminateProcessesGracefully(Process[] processes, TimeSpan timeout)
    {
        // Try to close gracefully
        Console.WriteLine($"Attempting to gracefully terminate {processes.Length} processes");

        foreach (var process in processes)
            ProcessCloseMainWindow(process);

        // Wait for the process to exit within the timeout
        foreach (var process in processes)
        {
            try
            {
                process.WaitForExit(timeout);
                Console.WriteLine($"Process with ID {process.Id} terminated gracefully.");
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                process.WaitForExit();
                Console.WriteLine($"Process with ID {process.Id} killed.");
            }
        }
    }

    // Live descendants of a process, found through each process's parent in /proc
    public static List<int> Descendants(int pid)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var child) || ParentId(child) is not int parent) continue;
            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(child);
        }

        var found = new List<int>();
        var queue = new Queue<int>([pid]);
        while (queue.TryDequeue(out var next))
        {
            if (!children.TryGetValue(next, out var list)) continue;
            foreach (var child in list.Where(child => !found.Contains(child)))
            {
                found.Add(child);
                queue.Enqueue(child);
            }
        }
        return found;
    }

    public static int? ParentId(int pid)
    {
        try
        {
            // The name in parentheses may hold spaces, so fields are counted from its closing one
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return int.Parse(fields[1]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static Process? GetLiveProcess(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static void ProcessCloseMainWindow(Process process)
    {
        try
        {
            process.CloseMainWindow();
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine($"The process with ID {process.Id} has closed.");
        }
    }
}