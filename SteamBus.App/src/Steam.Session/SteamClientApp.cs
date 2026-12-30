using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Playtron.Plugin;
using Steam.Config;
using Xdg.Directories;

public class SteamClientApp
{
    public const uint STEAM_CLIENT_APP_ID = 769;

    // TODO: Support switching steam client universe
    public const Universe UNIVERSE = Universe.Public;

    private static readonly TimeSpan STEAM_FORCEFULLY_QUIT_TIMEOUT = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan STEAM_START_TIMEOUT = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan STEAM_UPDATE_RESTART_TIMEOUT = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan STEAM_HEADLESS_SHUTDOWN_TIMEOUT = TimeSpan.FromSeconds(8);
    // A quit's shutdown takes up to 8 s and then 5 s to stop what is left
    internal TimeSpan PreviousClientExitTimeout { get; init; } = TimeSpan.FromSeconds(45);

    private const int START_ATTEMPTS = 3;
    // The client's exit can be seen before its last lines are, and a leftover bootstrapper can hold its stderr open
    private static readonly TimeSpan LastOutputTimeout = TimeSpan.FromSeconds(2);

    private const string COMMAND = "steam";
    private static string[] ARGUMENTS = [
        "-srt-logger-opened",
        "-silent"
    ];

    public Action<InstallStartedDescription>? OnDependencyInstallStarted;
    public Action<InstallProgressedDescription>? OnDependencyInstallProgressed;
    public Action<string>? OnDependencyInstallCompleted;
    public Action<(string appId, string error)>? OnDependencyInstallFailed;
    public Action<(string appId, string version)>? OnDependencyAppNewVersionFound;
    public Action<(string appId, uint step, uint steps)>? OnDependencyInstallStepChanged;
    public Action<string>? OnLaunchReady;
    public Action<(string appId, string error)>? OnLaunchError;

    // How long a client that exited mid-update has for its leftover bootstrapper to say the update is installed
    internal TimeSpan UpdateExitGrace { get; init; } = TimeSpan.FromSeconds(60);

    public bool running { get; private set; }
    public bool updating { get; private set; }
    // The client we started exited after its bootstrapper installed the update, a new start finishes it
    public bool UpdateInstalledBeforeExit { get; private set; }
    // Set by a caller that starts the client again itself after such an exit, and reports completion then
    public bool DeferCompletionAfterExit { get; set; }
    private bool updateInstalled;
    // The bootstrapper's last download error, if no download finished since
    private string? downloadError;
    // The client we are starting exited because it took another one to be running
    private TaskCompletionSource? foundRunningClient;
    // What a client that exits before it runs or installs its update has failed with
    public string ExitError => downloadError ?? DbusErrors.DependencyError;
    private TaskCompletionSource? installedAfterExit;
    private TaskCompletionSource? outputClosed;
    public bool loginFailed { get; private set; }
    public bool isLoggedIn { get; private set; }
    private bool isReady;
    private string updatingToVersion = "0";
    internal ClientUpdateSteps UpdateSteps { get; init; } = new();
    internal ClientSharedMemory SharedMemory { get; init; } = new();
    private Process? process;

    private TaskCompletionSource? updateStartedTask;
    public TaskCompletionSource? updateEndedTask { get; private set; }
    private TaskCompletionSource? startingTask;
    private TaskCompletionSource? runningTask;
    public TaskCompletionSource? readyTask { get; private set; }
    private TaskCompletionSource? endingTask;
    // Completes once the client we started has exited and its state is reset
    private TaskCompletionSource? clientExited;
    // The shutdown a quit asked for, until it begins: a launch before then keeps the client
    private CancellationTokenSource? pendingShutdown;
    private readonly object shutdownLock = new();
    // A quit came after the last launch, so a start that failed is not tried again
    private bool quitSinceLaunch;
    // Counts the shutdowns that began, such as a sign-out's: unlike a quit, a later launch does not take them back
    private int shutdowns;
    private Task? updateInstalledWatchdog;
    private readonly object updateLock = new();
    private bool waitForUi = true;

    private DisplayManager displayManager;
    private DepotConfigStore appsDepotConfigStore;
    private DepotConfigStore toolsDepotConfigStore;

    private SteamuiLogs steamuiLogs;

    public string forAppId = "";

    // Used to keep track when last successful login was
    public DateTime lastLoggedIn = DateTime.MinValue;

    public SteamClientApp(DisplayManager displayManager, DepotConfigStore appsDepotConfigStore, DepotConfigStore toolsDepotConfigStore)
    {
        this.displayManager = displayManager;
        this.appsDepotConfigStore = appsDepotConfigStore;
        this.toolsDepotConfigStore = toolsDepotConfigStore;
        this.steamuiLogs = new SteamuiLogs(SteamuiLogs.DefaultPath());
    }

    // The client's install directory in the tools store, which loads the record kept beside "common" and needs that directory to exist
    internal static string GetManifestDirectory()
    {
        return $"{BaseDirectory.DataHome}/steambus/tools/common/steam";
    }

    // Only printed once a logged in client shows its UI
    public static bool IsClientUiLine(string line) =>
        line.Contains("Desktop state changed") || line.Contains("reaping pid:");

    public static bool IsClientStartedLine(string line) =>
        IsClientUiLine(line) || line.Contains("Starting steamwebhelper");

    // Also printed on a headless display with no account logged in. Clients before Nov 2026 print the launcher
    // service line, the 64-bit client of Nov 13 2026 does not: it prints that its web helper and system query run.
    public static bool IsClientRunningLine(string line) =>
        IsClientStartedLine(line)
        || line.Contains("steam-runtime-launcher-service is running")
        || line.Contains("appid(cefwebhelper)")
        || line.Contains("Running query: 1 - GpuTopology");

    // Printed by the bootstrapper right before it restarts the updated client
    public static bool IsUpdateInstalledLine(string line) =>
        line.Contains("Update complete");

    public static bool IsAlreadyRunningLine(string line) =>
        line.Contains("Steam is already running, exiting");

    // The bootstrapper's own download errors. Offline it prints "Download failed: http error 0 (...)", no
    // HTTP status at all, and then "Steam needs to be online to update".
    public static string? DownloadErrorOf(string line)
    {
        if (line.Contains("needs to be online", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(line, @"http error 0\b", RegexOptions.IgnoreCase))
            return DbusErrors.NetworkRequired;
        if (line.Contains("Download failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("http error", StringComparison.OrdinalIgnoreCase))
            return DbusErrors.DownloadFailed;
        return null;
    }

    // An installed client only looks for an update about 2 minutes after it started. -forcesteamupdate makes its
    // bootstrapper check, and download what it finds, right at the start.
    internal static List<string> StartArguments(string username, bool offlineMode, bool checkForUpdate)
    {
        var arguments = new List<string>(ARGUMENTS);

        if (checkForUpdate) arguments.Add("-forcesteamupdate");

        if (!offlineMode)
        {
            arguments.Add("-login");
            arguments.Add(username);
        }

        return arguments;
    }

    // waitForUi: false returns as soon as the client runs, a client without an account never shows a UI.
    // checkForUpdate: the bootstrapper checks for an update at the start, for a client known to be outdated.
    public async Task Start(uint accountId, string forAppId, string username, bool offlineMode, bool waitForUi = true, bool checkForUpdate = false)
    {
        var shutdownsBefore = Volatile.Read(ref shutdowns);
        for (var attempt = 1; !await TryStart(accountId, forAppId, username, offlineMode, waitForUi, checkForUpdate, attempt, shutdownsBefore); attempt++)
            Console.WriteLine("Steam took its own bootstrapper for a running client, starting it again");
    }

    // The bootstrapper's update window holds steam.pipe until it has closed. When that takes longer than the start of
    // the client itself, the client finds the pipe open and the bootstrapper's pid in steam.pid, and exits.
    // False for that exit, unless it was the last attempt or a quit or a shutdown came meanwhile.
    private async Task<bool> TryStart(uint accountId, string forAppId, string username, bool offlineMode, bool waitForUi, bool checkForUpdate, int attempt, int shutdownsBefore)
    {
        this.forAppId = forAppId;

        if (startingTask != null) await startingTask.Task;
        // Only the first attempt is a launch, another one must not cancel a quit that came since
        if (attempt == 1) await WaitForPreviousClient();
        else await WaitForEndingClient();
        if (running) return true;

        this.waitForUi = waitForUi;

        // A client still running from our Steam root, e.g. one an earlier SteamBus left, would take our arguments
        var processes = OwnClientProcesses();
        if (processes.Length > 0)
        {
            var ending = endingTask = new();
            await ProcessUtils.TerminateProcessesGracefullyAsync(processes, STEAM_FORCEFULLY_QUIT_TIMEOUT);
            await Task.WhenAny([ending.Task, Task.Delay(3000)]);

            // A leftover we did not start never reports its exit, and a shutdown would wait on it forever
            ending.TrySetResult();
            if (endingTask == ending) endingTask = null;
        }

        // Segments the clients before this one left behind, while none of ours runs
        RemoveLeftSharedMemory();

        // From here on a quit's shutdown waits for startingTask
        if (attempt > 1 && StoppedSinceLaunch(shutdownsBefore)) throw DbusExceptionHelper.ThrowClientExited(ExitError);

        startingTask = new();
        runningTask = new();
        var exited = clientExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        updateStartedTask = new();
        updateEndedTask = new();
        updateInstalledWatchdog = null;

        // A start after an exit that installed the update continues that update's steps
        if (!UpdateInstalledBeforeExit) UpdateSteps.Reset();
        UpdateInstalledBeforeExit = false;
        updateInstalled = false;
        downloadError = null;
        var foundRunning = foundRunningClient = new(TaskCreationOptions.RunContinuationsAsynchronously);

        running = true;
        isReady = false;
        loginFailed = false;
        readyTask = new();
        isLoggedIn = false;
        steamuiLogs.Delete();

        // The client reads the list of libraries at its start
        await LibraryFoldersConfig.CreateAsync();

        // Verify all installed apps have correct config so steam client does not set them to update pending
        appsDepotConfigStore.VerifyAppsOsConfig(accountId);
        if (!string.IsNullOrEmpty(forAppId))
            appsDepotConfigStore.VerifyAppsStateFlag(uint.Parse(forAppId));

        // Make sure steam compatibility is enabled for all titles
        var globalConfig = new GlobalConfig(GlobalConfig.DefaultPath());
        globalConfig.SetProton9CompatForApp(0, 75);
        globalConfig.Save();

        var arguments = StartArguments(username, offlineMode, checkForUpdate);

        var startInfo = new ProcessStartInfo
        {
            FileName = COMMAND,
            Arguments = string.Join(" ", arguments),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        displayManager.ShowOn(startInfo);

        Console.WriteLine($"Launching steam client: DISPLAY={startInfo.EnvironmentVariables["DISPLAY"]} LANG=C {COMMAND} {string.Join(" ", arguments)}");

        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            // Required for Steam to run on Arm
            startInfo.EnvironmentVariables["STEAMOS"] = "1";
            startInfo.EnvironmentVariables["STEAM_RUNTIME"] = "1";
        }

        startInfo.EnvironmentVariables["DBUS_FATAL_WARNINGS"] = "0";
        startInfo.EnvironmentVariables["LANG"] = "C";
        SilencePlayback(startInfo);
        process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        process.OutputDataReceived += OnOutputDataReceived;
        process.ErrorDataReceived += OnErrorDataReceived;
        // Closes once every process holding the client's stderr is gone, the bootstrapper included
        var closed = outputClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        process.ErrorDataReceived += (_, e) => { if (e.Data == null) closed.TrySetResult(); };
        process.Exited += OnExited;

        ProcessLauncher.Start(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        AppDomain.CurrentDomain.ProcessExit += OnMainProcessExit;
        Console.CancelKeyPress += OnMainProcessExit;

        var processEndTask = process.WaitForExitAsync();

        using var cts = new CancellationTokenSource(STEAM_START_TIMEOUT);
        var timeoutTask = Task.Delay(Timeout.Infinite, cts.Token);

        var startedTask = waitForUi ? startingTask.Task : runningTask.Task;
        var completedTask = await Task.WhenAny(startedTask, updateStartedTask.Task, processEndTask, timeoutTask);

        if (completedTask == updateStartedTask?.Task)
        {
            Console.WriteLine("Steam client started during pre launch hook");
            throw DbusExceptionHelper.ThrowDependencyUpdateRequired();
        }

        if (completedTask == timeoutTask)
        {
            Console.WriteLine("Steam client start has timed out");
            var steamProcesses = OwnClientProcesses();
            await ProcessUtils.TerminateProcessesGracefullyAsync(steamProcesses, TimeSpan.FromSeconds(1));
            throw DbusExceptionHelper.ThrowTimeout();
        }

        if (ExitedBeforeStart(completedTask, processEndTask, updating))
        {
            if (attempt < START_ATTEMPTS)
            {
                await Task.WhenAny(foundRunning.Task, closed.Task, Task.Delay(LastOutputTimeout));

                // The next attempt needs this client's state reset
                if (foundRunning.Task.IsCompleted && await ExitedWithin([exited.Task], TimeSpan.FromSeconds(5)) && !StoppedSinceLaunch(shutdownsBefore)) return false;
            }

            Console.WriteLine($"Steam client exited before it started: {ExitError}");
            throw DbusExceptionHelper.ThrowClientExited(ExitError);
        }

        cts.Cancel();
        return true;
    }

    // The client's exit cancels the tasks a start waits on, and can do so before its process is seen to end.
    // An update in progress settles its own exit.
    internal static bool ExitedBeforeStart(Task completed, Task processEnd, bool updating) =>
        completed == processEnd || (completed.IsCanceled && !updating);

    private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data)) return;
        Console.WriteLine($"[Steam Client: stdout] {e.Data}");
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data)) return;
        Console.WriteLine($"[Steam Client: stderr] {e.Data}");
        OnClientOutput(e.Data);
    }

    // One line of the client's stderr, where the bootstrapper reports its update
    internal void OnClientOutput(string line)
    {
        var hasRunningString = IsClientUiLine(line);

        if (IsAlreadyRunningLine(line)) foundRunningClient?.TrySetResult();

        // An offline error stays the cause when the bootstrapper then reports the same failure in general terms
        if (DownloadErrorOf(line) is string lineError)
        {
            if (downloadError != DbusErrors.NetworkRequired) downloadError = lineError;
        }
        else if (line.Contains("Download Complete")) downloadError = null;

        // Client starting up, so reset initial variables
        if (line.Contains("Running Steam on"))
        {
            running = true;
            isReady = false;
            loginFailed = false;
            isLoggedIn = false;

            if (startingTask == null) startingTask = new();
            if (readyTask == null) readyTask = new();
        }

        // Mark update as complete once the restarted client runs, a client without an account never prints the UI lines.
        // startingTask is only set while a client is (re)starting, so a background update of an already running
        // client is not completed by the lines that client prints before it restarts
        if (IsClientRunningLine(line))
        {
            runningTask?.TrySetResult();
            runningTask = null;

            if (updating && startingTask != null)
                OnUpdateCompleted();
        }

        if (IsUpdateInstalledLine(line) && (updating || installedAfterExit != null))
        {
            updateInstalled = true;
            installedAfterExit?.TrySetResult();

            // Fallback in case the restarted client output is not recognised
            if (updating) StartUpdateInstalledWatchdog();
        }

        // Mark steam client as started when it outputs this string, a client that never shows a UI is started once it runs
        if (startingTask != null && (IsClientStartedLine(line) || (!waitForUi && IsClientRunningLine(line))))
        {
            Console.WriteLine("Steam client has started");

            startingTask.TrySetResult();
            startingTask = null;

            updateStartedTask?.TrySetCanceled();
            updateStartedTask = null;
            updateEndedTask?.TrySetCanceled();
            updateEndedTask = null;
        }

        // Mark steam client as running
        if (hasRunningString && readyTask != null && !isReady)
        {
            isReady = true;

            _ = Task.Run(async () =>
            {
                var delay = TimeSpan.FromMilliseconds(100);
                var res = await AsyncUtils.WaitForConditionAsync(async () =>
                {
                    if (!running)
                    {
                        return true;
                    }
                    if (!steamuiLogs.Exists())
                    {
                        return false;
                    }

                    if (await steamuiLogs.IsLoginFailed())
                    {
                        Console.Error.WriteLine("Steam client login failed");
                        loginFailed = true;
                        readyTask.TrySetCanceled();
                        readyTask = null;
                        OnLaunchError?.Invoke((forAppId, DbusErrors.PreLaunchError));
                        RunSteamShutdown();
                    }
                    else
                    {
                        await Task.Delay(2000);

                        // A game may start as soon as the client is ready, and the client has its final version by now
                        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                        {
                            var starting = readyTask;
                            await ArmClientLibrary.UpdateForLaunch(SteamConfig.GetConfigDirectory(), SteamLinksDirectory());
                            // The client exited meanwhile, which settled this start
                            if (starting == null || readyTask != starting) return true;
                        }

                        lastLoggedIn = DateTime.UtcNow;
                        isLoggedIn = true;
                        readyTask.TrySetResult();
                        readyTask = null;
                        Console.WriteLine("Steam client is ready");
                        OnLaunchReady?.Invoke(forAppId);
                    }

                    return true;
                }, delay, STEAM_START_TIMEOUT);

                if (!res)
                {
                    Console.Error.WriteLine("Timed out waiting for steamui_login.txt file to populate");
                    loginFailed = true;
                    readyTask.TrySetCanceled();
                    readyTask = null;
                    OnLaunchError?.Invoke((forAppId, DbusErrors.PreLaunchError));
                    RunSteamShutdown();
                }
            });

            return;
        }

        // Get version of new steam client update
        if (line.Contains("Downloaded new manifest"))
        {
            var match = Regex.Match(line, @"version\s(\d+),");
            if (match.Success)
            {
                updatingToVersion = match.Groups[1].Value;
                Console.WriteLine($"New steam client version: {updatingToVersion}");
            }
            else
                Console.Error.WriteLine("Failed to parse steam client version");

            var manifest = ClientUpdateSteps.ParseManifest(line);
            if (manifest != null && UpdateSteps.OnManifest(manifest, updating))
            {
                // The restarted client downloads again, so the last step's watchdog no longer applies
                updateInstalledWatchdog = null;
                updateInstalled = false;
                ReportUpdateStep();
            }

            return;
        }

        // Unpacking has no progress of its own, say once per step that the download is being installed
        if (updating && ClientUpdateSteps.IsInstallingLine(line) && UpdateSteps.OnInstalling())
        {
            OnDependencyInstallProgressed?.Invoke(new InstallProgressedDescription
            {
                AppId = STEAM_CLIENT_APP_ID.ToString(),
                Stage = (uint)DownloadStage.Verifying,
                DownloadedBytes = UpdateSteps.TotalBytes,
                TotalDownloadSize = UpdateSteps.TotalBytes,
                Progress = 100,
            });
            return;
        }

        // Process steam client update
        if (line.Contains("Downloading update"))
        {
            // A client that already runs downloads its next version for its next start. Nothing waits for that, and a
            // client that is closed before then has not failed to update.
            if (!updating && running && startingTask == null) return;

            var match = Regex.Match(line, @"\(([\d,]+) of ([\d,]+) (\w+)\)");
            string currentBytes = match.Success ? match.Groups[1].Value.Replace(",", "") : "0";
            string totalBytes = match.Success ? match.Groups[2].Value.Replace(",", "") : "0";
            string unit = match.Success ? match.Groups[3].Value : "KB";

            ulong currentBytesValue = ulong.Parse(currentBytes);
            ulong totalBytesValue = ulong.Parse(totalBytes);

            currentBytesValue = ConversionUtils.ConvertToBytes(currentBytesValue, unit);
            totalBytesValue = ConversionUtils.ConvertToBytes(totalBytesValue, unit);

            var progress = totalBytesValue == 0 ? 100 : (double)currentBytesValue * 100 / totalBytesValue;

            // If not updating yet, send update start event
            if (!updating)
            {
                var manifestDir = GetManifestDirectory();
                Directory.CreateDirectory(manifestDir);
                toolsDepotConfigStore.EnsureEntryExists(manifestDir, STEAM_CLIENT_APP_ID, "Steam");
                toolsDepotConfigStore.SetNewVersion(STEAM_CLIENT_APP_ID, uint.Parse(updatingToVersion), "public", "english", "linux", []);
                toolsDepotConfigStore.SetDownloadStage(STEAM_CLIENT_APP_ID, null);
                toolsDepotConfigStore.Save(STEAM_CLIENT_APP_ID);

                Console.WriteLine("Steam client update has started");
                updating = true;
                OnUpdateStarted(updatingToVersion, totalBytesValue);
                // Steps left from a client that exited after installing one go on from there
                if (UpdateSteps.Step > 0) UpdateSteps.Continue();
                else UpdateSteps.Start();
                if (match.Success) UpdateSteps.OnDownloadProgress(totalBytesValue);
                ReportUpdateStep();
            }
            // "Downloading update..." without sizes starts a download, it is not 100% of one
            else if (match.Success)
            {
                UpdateSteps.OnDownloadProgress(totalBytesValue);
                toolsDepotConfigStore.SetDownloadStage(STEAM_CLIENT_APP_ID, DownloadStage.Downloading);
                toolsDepotConfigStore.SetCurrentSize(STEAM_CLIENT_APP_ID, currentBytesValue);
                toolsDepotConfigStore.SetTotalSize(STEAM_CLIENT_APP_ID, totalBytesValue);
                toolsDepotConfigStore.Save(STEAM_CLIENT_APP_ID);

                Console.WriteLine($"Current steam download at {progress:F2}% ({currentBytesValue} / {totalBytesValue} bytes)");

                // If already updating, send progress
                OnDependencyInstallProgressed?.Invoke(new InstallProgressedDescription
                {
                    AppId = STEAM_CLIENT_APP_ID.ToString(),
                    Stage = (uint)DownloadStage.Downloading,
                    DownloadedBytes = currentBytesValue,
                    TotalDownloadSize = totalBytesValue,
                    Progress = progress,
                });
            }

            // Complete update start task
            if (updateStartedTask != null)
            {
                updateStartedTask.TrySetResult();
                updateStartedTask = null;
            }

            if (updateEndedTask == null)
                updateEndedTask = new();
        }
    }

    private void ReportUpdateStep()
    {
        Console.WriteLine($"Steam client update step {UpdateSteps.Step} of {UpdateSteps.Steps}");
        OnDependencyInstallStepChanged?.Invoke((STEAM_CLIENT_APP_ID.ToString(), UpdateSteps.Step, UpdateSteps.Steps));
    }

    public void OnUpdateStarted(string? version = null, ulong? totalBytes = null)
    {
        if (version == null || totalBytes == null)
        {
            var info = toolsDepotConfigStore.GetInstalledAppInfo(STEAM_CLIENT_APP_ID)?.Info;
            version ??= info?.Version ?? "0";
            totalBytes ??= info?.TotalDownloadSize ?? 0;

            OnDependencyInstallStarted?.Invoke(new InstallStartedDescription
            {
                AppId = STEAM_CLIENT_APP_ID.ToString(),
                Version = version,
                InstallDirectory = SteamConfig.GetConfigDirectory(),
                TotalDownloadSize = (ulong)totalBytes,
                RequiresInternetConnection = true,
                Os = "linux",
                Language = "",
            });
        }
    }

    private void OnUpdateCompleted()
    {
        lock (updateLock)
        {
            if (!updating) return;
            updating = false;
        }

        toolsDepotConfigStore.SetDownloadStage(STEAM_CLIENT_APP_ID, null);
        toolsDepotConfigStore.Save(STEAM_CLIENT_APP_ID);

        Console.WriteLine("Steam client update has completed");
        UpdateSteps.Reset();
        OnDependencyInstallCompleted?.Invoke(STEAM_CLIENT_APP_ID.ToString());

        updateInstalledWatchdog = null;
        updateEndedTask?.TrySetResult();
        updateEndedTask = null;
    }

    private void StartUpdateInstalledWatchdog()
    {
        if (updateInstalledWatchdog != null) return;

        var endedTask = updateEndedTask;
        var step = UpdateSteps.Step;
        updateInstalledWatchdog = Task.Run(async () =>
        {
            await Task.Delay(STEAM_UPDATE_RESTART_TIMEOUT);

            // Client is still alive after the update was installed, an exit would have failed it in OnExited.
            // A restarted client that downloads again moved on to the next step, which has its own watchdog
            if (updating && running && endedTask != null && ReferenceEquals(updateEndedTask, endedTask) && step == UpdateSteps.Step)
            {
                Console.Error.WriteLine("Timed out waiting for the restarted steam client to report it is running, assuming the update completed");
                OnUpdateCompleted();
            }
        });
    }

    private void OnExited(object? sender, EventArgs e)
    {
        // Reload depot config store in case steam client changed the manifests
        _ = toolsDepotConfigStore.Reload();

        int? exitCode = null;
        try
        {
            exitCode = process?.ExitCode;
        }
        catch (InvalidOperationException) { }
        process = null;

        OnClientExited(exitCode);
    }

    internal void OnClientExited(int? exitCode)
    {
        Console.WriteLine($"Steam client exited with code {exitCode}");

        updateInstalledWatchdog = null;
        bool wasUpdating;
        lock (updateLock)
        {
            wasUpdating = updating;
            updating = false;
        }

        // The update is settled once its bootstrapper is done, which can outlive the process we started
        var ended = updateEndedTask;
        updateEndedTask = null;
        if (wasUpdating)
        {
            installedAfterExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = SettleUpdateAfterExit(exitCode, outputClosed, installedAfterExit, ended);
        }
        else
        {
            UpdateSteps.Reset();
            ended?.TrySetCanceled();
        }

        running = false;
        startingTask?.TrySetCanceled();
        startingTask = null;
        runningTask?.TrySetCanceled();
        runningTask = null;
        readyTask?.TrySetResult();
        readyTask = null;
        updateStartedTask?.TrySetCanceled();
        updateStartedTask = null;

        // Its web helper can outlive it for a moment, the next start removes what that one still held
        RemoveLeftSharedMemory();

        AppDomain.CurrentDomain.ProcessExit -= OnMainProcessExit;
        Console.CancelKeyPress -= OnMainProcessExit;

        // Last, and never inline: a launch waiting for this exit starts the next client, whose tasks the
        // lines above would otherwise cancel
        var exited = clientExited;
        clientExited = null;
        var ending = endingTask;
        endingTask = null;
        exited?.TrySetResult();
        ending?.TrySetResult();
    }

    // A quit asks for the client to shut down once its cloud sync is done. A launch before that keeps it.
    public CancellationToken RequestShutdown()
    {
        lock (shutdownLock)
        {
            pendingShutdown?.Cancel();
            pendingShutdown = new();
            quitSinceLaunch = true;
            return pendingShutdown.Token;
        }
    }

    private bool StoppedSinceLaunch(int shutdownsBefore)
    {
        lock (shutdownLock) return quitSinceLaunch || Volatile.Read(ref shutdowns) != shutdownsBefore;
    }

    // A launch keeps a client whose shutdown has not begun, and waits for one that is shutting down
    public async Task WaitForPreviousClient()
    {
        lock (shutdownLock)
        {
            if (pendingShutdown != null) Console.WriteLine("Keeping the steam client a quit was about to shut down");
            pendingShutdown?.Cancel();
            pendingShutdown = null;
            quitSinceLaunch = false;
        }
        await WaitForEndingClient();
    }

    private async Task WaitForEndingClient()
    {
        Task? ending;
        lock (shutdownLock) ending = endingTask?.Task;
        if (ending == null) return;

        Console.WriteLine("Waiting for the previous steam client to exit");
        try
        {
            await ending.WaitAsync(PreviousClientExitTimeout);
        }
        catch (TimeoutException)
        {
            Console.WriteLine("The previous steam client did not exit");
            throw DbusExceptionHelper.ThrowTimeout($"The previous Steam client did not exit within {PreviousClientExitTimeout.TotalSeconds:F0} s");
        }
    }

    // Runs from the client's exit event too, where an exception would end SteamBus
    void RemoveLeftSharedMemory()
    {
        try
        {
            SharedMemory.RemoveOrphans();
        }
        catch (Exception e)
        {
            Console.WriteLine($"Could not remove the Steam client's shared memory: {e}");
        }
    }

    // A client killed while installing (exit 137) leaves its bootstrapper running, which still finishes the
    // update and says so. Only an update it never finished has failed.
    private async Task SettleUpdateAfterExit(int? exitCode, TaskCompletionSource? closed, TaskCompletionSource installed, TaskCompletionSource? ended)
    {
        if (!updateInstalled)
            await Task.WhenAny(closed?.Task ?? Task.Delay(Timeout.Infinite), installed.Task, Task.Delay(UpdateExitGrace));

        if (ReferenceEquals(installedAfterExit, installed)) installedAfterExit = null;

        if (updateInstalled)
        {
            Console.WriteLine($"Steam client exited with code {exitCode} after its update was installed");
            UpdateInstalledBeforeExit = true;
            toolsDepotConfigStore.SetDownloadStage(STEAM_CLIENT_APP_ID, null);
            toolsDepotConfigStore.Save(STEAM_CLIENT_APP_ID);
            if (!DeferCompletionAfterExit)
            {
                UpdateSteps.Reset();
                OnDependencyInstallCompleted?.Invoke(STEAM_CLIENT_APP_ID.ToString());
            }
            ended?.TrySetResult();
        }
        else
        {
            // A client that exits or crashes mid-update without a download error did not fail to download
            var error = ExitError;
            Console.WriteLine($"Steam client update has failed: {error}");
            UpdateSteps.Reset();
            OnDependencyInstallFailed?.Invoke((STEAM_CLIENT_APP_ID.ToString(), error));
            ended?.TrySetCanceled();
        }
    }

    private void OnMainProcessExit(object? sender, EventArgs e)
    {
        var r = running;
        running = false;
        if (r && process != null) ShutdownSteamWithTimeout(TimeSpan.FromSeconds(20));
    }

    bool ShutdownSteamWithTimeout(TimeSpan timeout)
    {
        var processes = OwnClientProcesses();
        if (RunSteamShutdown() & !WaitForSteamProcessesToExit(processes, timeout))
        {
            ProcessUtils.TerminateProcessesGracefully(processes, TimeSpan.FromSeconds(5));
            return true;
        }

        return false;
    }

    bool WaitForSteamProcessesToExit(Process[] processes, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < timeout)
        {
            // Check if any of our Steam processes are still running
            bool steamRunning = processes.Any(IsAlive);

            if (!steamRunning)
            {
                return true; // Steam has shut down
            }

            Thread.Sleep(300);
        }

        Console.WriteLine("Timed out waiting for steam client to exit");

        return false; // Timeout reached
    }

    // cancel: a quit's shutdown request, which a launch cancels until the shutdown begins
    public async Task<bool> ShutdownSteamWithTimeoutAsync(TimeSpan timeout, CancellationToken cancel = default)
    {
        if (startingTask != null) await startingTask.Task;
        if (endingTask != null) await endingTask.Task;

        TaskCompletionSource ending;
        lock (shutdownLock)
        {
            if (cancel.IsCancellationRequested) return false;
            if (pendingShutdown != null && pendingShutdown.Token == cancel) pendingShutdown = null;
            ending = endingTask = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            // The client we started reports its exit after its state is reset, a launch waiting on this then finds it gone
            var processes = OwnClientProcesses();
            var exits = processes.Select(ExitOf).ToList();
            if (clientExited != null) exits.Add(clientExited.Task);

            if (!RunSteamShutdown() || await ExitedWithin(exits, timeout)) return false;

            Console.WriteLine("Timed out waiting for steam client to exit");
            await ProcessUtils.TerminateProcessesGracefullyAsync(processes, TimeSpan.FromSeconds(5));
            await ExitedWithin(exits, TimeSpan.FromSeconds(5));
            return true;
        }
        finally
        {
            ending.TrySetResult();
            if (endingTask == ending) endingTask = null;
        }
    }

    static Task ExitOf(Process process) => process.WaitForExitAsync().ContinueWith(_ => { }, TaskScheduler.Default);

    internal static async Task<bool> ExitedWithin(IEnumerable<Task> exits, TimeSpan timeout)
    {
        try
        {
            await Task.WhenAll(exits).WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async Task<bool> WaitForSteamCloud(uint userid, uint appid, TimeSpan timeout, CancellationToken cancel = default)
    {
        bool steamRunning = OwnClientProcesses().Length > 0;
        if (!steamRunning)
        {
            return true;
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            try
            {
                var cacheFile = new RemoteCache(userid, appid);
                bool isSyncing = cacheFile.MapRemoteCacheFiles().Any(file => file.Value.SyncState == ERemoteStorageSyncState.inprogress);
                if (!isSyncing) return true;
            }
            catch (IOException)
            {
                Console.WriteLine("Remotecache file is in use");
            }

            await Task.Delay(500, cancel);
        }
        return false;
    }

    // Where the client keeps its pid, its pipe and the links to its libraries
    internal static string SteamLinksDirectory()
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Join(home.TrimEnd('/'), ".steam");
    }

    // Steam's client writes its pid to steam.pid and holds steam.pipe open while it runs. Like steam.sh, a pid
    // counts only while its process holds our pipe, so a recycled pid or another HOME's client never does.
    internal static int? RootClientId()
    {
        var configDirectory = SteamLinksDirectory();
        var pipe = Path.Join(configDirectory, "steam.pipe");
        try
        {
            var pid = int.Parse(File.ReadAllText(Path.Join(configDirectory, "steam.pid")).Trim());
            foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
            {
                try
                {
                    if (new FileInfo(fd).LinkTarget == pipe) return pid;
                }
                catch (IOException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) { }

        return null;
    }

    // The client we started, the client running from our Steam root, and their descendants named steam.
    // Any other Steam, e.g. one a workspace runs, is not ours to stop.
    internal Process[] OwnClientProcesses()
    {
        var ids = new List<int>();
        var started = process;
        try
        {
            if (started != null && !started.HasExited) ids.Add(started.Id);
        }
        catch (InvalidOperationException) { }
        if (RootClientId() is int rootClient && !ids.Contains(rootClient)) ids.Add(rootClient);

        foreach (var root in ids.ToArray())
        {
            foreach (var id in ProcessUtils.Descendants(root))
            {
                if (!ids.Contains(id) && ProcessUtils.GetLiveProcess(id)?.ProcessName == COMMAND) ids.Add(id);
            }
        }

        return ids.Select(ProcessUtils.GetLiveProcess).OfType<Process>().ToArray();
    }

    static bool IsAlive(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // Nobody sees this client, so its toasts must not be heard either. Recording has to keep working: the
    // client records the microphone for games that use Steam voice, so PulseAudio itself stays reachable.
    internal static void SilencePlayback(ProcessStartInfo startInfo)
    {
        // A sink that does not exist, and no falling back to the default one: playback streams fail to open
        startInfo.EnvironmentVariables["PULSE_SINK"] = "steambus-no-output";
        startInfo.EnvironmentVariables["PULSE_PROP"] = "node.dont-fallback=true";
        // Chromium falls back to ALSA when PulseAudio is down, SDL talks to PipeWire directly
        startInfo.EnvironmentVariables["ALSA_CONFIG_PATH"] = "/dev/null";
        startInfo.EnvironmentVariables["SDL_AUDIO_DRIVER"] = "dummy";
        startInfo.EnvironmentVariables["SDL_AUDIODRIVER"] = "dummy";
    }

    public bool RunSteamShutdown()
    {
        // Also when no client runs, which is so between two attempts of a start
        Interlocked.Increment(ref shutdowns);

        if (!running || OwnClientProcesses().Length == 0)
        {
            running = false;
            return false;
        }

        Console.WriteLine("Shutting down steam client");

        try
        {
            var display = displayManager.GetHeadlessDisplayId();

            // Start the steam -shutdown command
            var startInfo = new ProcessStartInfo
            {
                FileName = "steam",
                Arguments = "-shutdown",
                UseShellExecute = true,
                CreateNoWindow = true
            };
            startInfo.EnvironmentVariables["DISPLAY"] = display;
            startInfo.EnvironmentVariables["LANG"] = "C";

            using (var shutdownProcess = Process.Start(startInfo))
            {
                if (shutdownProcess == null)
                {
                    Console.WriteLine("Failed to start the steam -shutdown command.");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error while shutting down Steam: {ex.Message}");
            return false;
        }
    }
}