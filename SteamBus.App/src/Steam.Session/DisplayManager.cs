using System.Diagnostics;

public class DisplayManager
{
    private static readonly string[] HeadlessArguments = { "-noreset", "-ac", HeadlessDisplayId, "-screen", "0", "800x600x24" };
    private static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(1);

    private bool IsRunning = false;

    private const string HeadlessDisplayId = ":97";
    private const string HeadlessCommand = "Xvfb";
    private const int MaxRetry = 3;

    public DisplayManager() : this(startHeadless: true) { }

    // Tests run without Xvfb, so the client gets $DISPLAY
    internal DisplayManager(bool startHeadless)
    {
        if (!startHeadless) return;

        _ = Task.Run(async () =>
        {
            int retryCount = 0;

            while (true)
            {
                IsRunning = true;

                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = HeadlessCommand,
                        Arguments = string.Join(" ", HeadlessArguments),
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using var process = Process.Start(startInfo);
                    if (process != null)
                    {
                        Console.WriteLine($"Running headless display manager with ID: {HeadlessDisplayId}");

                        AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
                        {
                            try
                            {
                                if (!process.HasExited)
                                {
                                    Console.WriteLine($"Terminating process with PID: {process.Id}");
                                    process.Kill();
                                }
                            }
                            catch (Exception exception)
                            {
                                Console.Error.WriteLine($"Failed to terminate display manager, err:{exception}");
                            }
                        };

                        await process.WaitForExitAsync();
                        if (process.ExitCode != 0)
                        {
                            throw new Exception($"Process exited with code {process.ExitCode}");
                        }
                    }

                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error running display manager: {ex.Message}");
                    retryCount++;

                    var processes = LeftoverHeadlessDisplay();
                    await ProcessUtils.TerminateProcessesGracefullyAsync(processes, TimeSpan.FromMilliseconds(100));

                    await Task.Delay(RetryTime);
                }

                IsRunning = false;

                if (retryCount > MaxRetry)
                {
                    Console.WriteLine("Exceeded number of retries for display manager. Please restart if required.");
                    break;
                }
            }
        });
    }

    // An Xvfb that holds our display with our arguments, e.g. one an earlier SteamBus left. Other displays are not ours.
    internal static Process[] LeftoverHeadlessDisplay(string lockDirectory = "/tmp")
    {
        try
        {
            var pid = int.Parse(File.ReadAllText(Path.Join(lockDirectory, $".X{HeadlessDisplayId.TrimStart(':')}-lock")).Trim());
            var arguments = File.ReadAllText($"/proc/{pid}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (ProcessUtils.GetLiveProcess(pid) is { } process && process.ProcessName == HeadlessCommand
                && arguments.TakeLast(HeadlessArguments.Length).SequenceEqual(HeadlessArguments))
                return [process];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) { }

        return [];
    }

    public string GetHeadlessDisplayId()
    {
        return IsRunning ? HeadlessDisplayId : Environment.GetEnvironmentVariable("DISPLAY") ?? ":0";
    }

    // Starts the client on our display. GTK picks Wayland over $DISPLAY, so the setup dialogs its
    // bootstrapper shows with zenity opened on whatever workspace was on screen; on the headless
    // display they stay hidden with the client.
    public void ShowOn(ProcessStartInfo startInfo) => ShowOn(startInfo, IsRunning);

    internal static void ShowOn(ProcessStartInfo startInfo, bool headless)
    {
        startInfo.EnvironmentVariables["DISPLAY"] = headless ? HeadlessDisplayId : Environment.GetEnvironmentVariable("DISPLAY") ?? ":0";
        if (!headless) return;
        startInfo.EnvironmentVariables.Remove("WAYLAND_DISPLAY");
        startInfo.EnvironmentVariables["GDK_BACKEND"] = "x11";
    }

    public bool IsRunningStatus()
    {
        return IsRunning;
    }
}
