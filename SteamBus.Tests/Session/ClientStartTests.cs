using Xdg.Directories;
using static SteamBus.Tests.Session.SessionHarness;

namespace SteamBus.Tests.Session;

// Starts a shell script named steam that prints what the real client printed, so no real Steam is touched.
[NonParallelizable, System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class ClientStartTests
{
  // Output of the 64-bit client of Nov 13 2026 (1794536281) on a headless display with no account logged in,
  // trimmed. It prints no launcher service, web helper start or UI line, only these.
  static readonly string[] NoAccountClientLines = [
    "steam.sh[11245]: Starting SteamRT3 Steam",
    "[2026-12-07 14:15:59] Startup - updater built Nov 13 2026 02:01:47",
    "[2026-12-07 14:15:59] Verifying installation...",
    "[2026-12-07 14:15:59] Verification complete",
    "XOpenIM() failed, LANG = C",
    "Running query: 1 - GpuTopology",
    "Exit code: 0",
    "12/07 14:16:00 Init: Installing breakpad exception handler for appid(cefwebhelper)/version(1794536281)/tid(11773)",
    "[1207/141603.240612:ERROR:atom_cache.cc(229)] Add STEAM_GAME to kAtomsToCache",
  ];

  // Like Steam's client: writes steam.pid and holds steam.pipe open, `-shutdown` asks it to quit.
  // Writes its arguments and the recorded output next to itself.
  const string FakeSteam = """
    #!/bin/sh
    config="$HOME/.steam"
    if [ "$1" = "-shutdown" ]; then
      kill "$(cat "$config/steam.pid")"
      exit 0
    fi
    here=$(dirname "$0")
    printf '%s\n' "$@" > "$here/arguments"
    echo start >> "$here/starts"
    # The client that finds its bootstrapper's update window still open
    if [ "$(wc -l < "$here/starts")" -le "$(cat "$here/already-running" 2>/dev/null || echo 0)" ]; then
      while [ -e "$here/hold" ]; do sleep 0.05; done
      line="Steam is already running, exiting (command line was forwarded)."
      # With late-line, it only comes once the client has exited
      if [ -e "$here/late-line" ]; then (sleep 0.5; echo "$line" >&2) & else echo "$line" >&2; fi
      exit 0
    fi
    mkdir -p "$config"
    exec 3>>"$config/steam.pipe"
    # A segment it holds while it runs and leaves behind when it quits, like the real client
    if [ -n "${FAKE_SHM:-}" ]; then exec 4>"$FAKE_SHM/u$(id -u)-Shm_client$$"; fi
    echo $$ > "$config/steam.pid"
    cat "$here/output" >&2
    while :; do sleep 0.2 4>&-; done
    """;

  string scratch = "";
  string? savedPath;

  static string OurConfig => Path.Join(Environment.GetEnvironmentVariable("HOME"), ".steam");

  [SetUp]
  public void SetUp()
  {
    scratch = Directory.CreateTempSubdirectory("steambus-client-start-").FullName;
    var bin = Directory.CreateDirectory(Path.Join(scratch, "bin")).FullName;
    var script = Path.Join(bin, "steam");
    File.WriteAllText(script, FakeSteam + "\n");
    File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    File.WriteAllLines(Path.Join(bin, "output"), NoAccountClientLines);
    savedPath = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", $"{bin}:{savedPath}");
    if (Directory.Exists(OurConfig)) Directory.Delete(OurConfig, recursive: true);
  }

  [TearDown]
  public void TearDown()
  {
    Environment.SetEnvironmentVariable("PATH", savedPath);
    Environment.SetEnvironmentVariable("FAKE_SHM", null);
    Directory.Delete(scratch, recursive: true);
  }

  static async Task<SteamClientApp> CreateApp(ClientSharedMemory? sharedMemory = null)
  {
    var tools = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus", "tools")).FullName;
    return new SteamClientApp(new DisplayManager(startHeadless: false), await DepotConfigStore.CreateAsync([]), await DepotConfigStore.CreateAsync([tools])) { SharedMemory = sharedMemory ?? new() };
  }

  // The start waits for the client to run, a missing line would keep it for the 60 s start timeout
  [Test, Timeout(60_000)]
  public async Task ClientWithNoAccountOfNovember2026IsSeenAsRunning()
  {
    var app = await CreateApp();
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
      Assert.That(app.running, Is.True);
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
  }

  [TestCase(1)]
  [TestCase(2)]
  [Timeout(60_000)]
  public async Task AClientThatTakesItsBootstrapperForARunningOneIsStartedAgain(int exits)
  {
    File.WriteAllText(Path.Join(scratch, "bin", "already-running"), $"{exits}");
    var app = await CreateApp();
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
      Assert.That(app.running, Is.True);
      Assert.That(Starts(), Is.EqualTo(exits + 1));
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
  }

  [Test, Timeout(60_000)]
  public async Task AClientThatAlwaysFindsARunningOneFailsToStart()
  {
    File.WriteAllText(Path.Join(scratch, "bin", "already-running"), "99");
    var app = await CreateApp();
    string? error = null;
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
    }
    catch (Tmds.DBus.DBusException e)
    {
      error = e.ErrorName;
    }

    Assert.That(error, Is.EqualTo(DbusErrors.DependencyError));
    Assert.That(Starts(), Is.EqualTo(3));
  }

  [Test, Timeout(60_000)]
  public async Task AClientWhoseLastLineComesAfterItsExitIsStartedAgain()
  {
    File.WriteAllText(Path.Join(scratch, "bin", "already-running"), "1");
    File.WriteAllText(Path.Join(scratch, "bin", "late-line"), "");
    var app = await CreateApp();
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
      Assert.That(app.running, Is.True);
      Assert.That(Starts(), Is.EqualTo(2));
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
  }

  [Test, Timeout(60_000)]
  public async Task AQuitDuringAFailedAttemptIsNotFollowedByAnotherOne()
  {
    CancellationToken shutdown = default;
    await AssertNoOtherAttemptAfter(app =>
    {
      shutdown = app.RequestShutdown();
      return Task.CompletedTask;
    });
    Assert.That(shutdown.IsCancellationRequested, Is.False);
  }

  // A sign-out, an account switch and disabling the client shut it down without a quit
  [Test, Timeout(60_000)]
  public Task AShutdownDuringAFailedAttemptIsNotFollowedByAnotherOne() => AssertNoOtherAttemptAfter(app =>
  {
    app.RunSteamShutdown();
    return Task.CompletedTask;
  });

  // The other account's launch must not let the start of the one before it go on
  [Test, Timeout(60_000)]
  public Task ALaunchAfterAShutdownDoesNotBringBackTheFailedAttempt() => AssertNoOtherAttemptAfter(async app =>
  {
    app.RunSteamShutdown();
    await app.WaitForPreviousClient();
  });

  async Task AssertNoOtherAttemptAfter(Func<SteamClientApp, Task> stop)
  {
    var hold = Path.Join(scratch, "bin", "hold");
    File.WriteAllText(Path.Join(scratch, "bin", "already-running"), "1");
    File.WriteAllText(hold, "");
    var app = await CreateApp();
    try
    {
      var start = app.Start(0, "", "", offlineMode: false, waitForUi: false);
      await WaitUntil(() => File.Exists(Path.Join(scratch, "bin", "starts")), "the first attempt runs", 10);

      await stop(app);
      File.Delete(hold);

      string? error = null;
      try
      {
        await start.WaitAsync(TimeSpan.FromSeconds(20));
      }
      catch (Tmds.DBus.DBusException e)
      {
        error = e.ErrorName;
      }

      Assert.That(error, Is.EqualTo(DbusErrors.DependencyError));
      Assert.That(Starts(), Is.EqualTo(1));
      Assert.That(app.running, Is.False);
    }
    finally
    {
      File.Delete(hold);
      if (app.running) await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
  }

  int Starts() => File.ReadAllLines(Path.Join(scratch, "bin", "starts")).Length;

  [TestCase(false, false)]
  [TestCase(true, true)]
  [Timeout(60_000)]
  public async Task OnlyAnOutdatedClientIsToldToCheckForAnUpdate(bool checkForUpdate, bool expected)
  {
    var app = await CreateApp();
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false, checkForUpdate: checkForUpdate).WaitAsync(TimeSpan.FromSeconds(20));
      var arguments = File.ReadAllLines(Path.Join(scratch, "bin", "arguments"));
      Assert.That(arguments.Contains("-forcesteamupdate"), Is.EqualTo(expected));
      Assert.That(arguments, Does.Contain("-silent").And.Contain("-login"));
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
  }

  // The client leaves its segments in /dev/shm on every run. A start removes what earlier clients left,
  // keeps what the running one holds, and its exit removes its own.
  [Test, Timeout(60_000)]
  public async Task ClientSharedMemoryIsRemovedOnceNoProcessHoldsIt()
  {
    var shm = Directory.CreateDirectory(Path.Join(scratch, "shm")).FullName;
    var segments = $"u{ClientSharedMemory.UserId()}-Shm_*";
    var left = Path.Join(shm, $"u{ClientSharedMemory.UserId()}-Shm_1bbb2d49");
    File.WriteAllBytes(left, new byte[16]);
    Environment.SetEnvironmentVariable("FAKE_SHM", shm);

    // Only this test's processes: an unreadable one elsewhere on the machine would rightly stop the cleanup
    var proc = Directory.CreateDirectory(Path.Join(scratch, "proc")).FullName;
    File.CreateSymbolicLink(Path.Join(proc, "self"), "/proc/self");
    File.CreateSymbolicLink(Path.Join(proc, Environment.ProcessId.ToString()), $"/proc/{Environment.ProcessId}");
    var app = await CreateApp(new ClientSharedMemory(shm, proc));
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
      Assert.That(File.Exists(left), Is.False, "the start removes a segment an earlier client left");
      Assert.That(Directory.GetFiles(shm, segments), Has.Length.EqualTo(1), "the running client keeps its own");
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }

    var deadline = DateTime.UtcNow.AddSeconds(10);
    while ((app.running || Directory.GetFiles(shm, segments).Length > 0) && DateTime.UtcNow < deadline)
      await Task.Delay(100);
    Assert.That(Directory.GetFiles(shm, segments), Is.Empty, "the exit removes the segment the client left");
  }

  sealed class BrokenSharedMemory : ClientSharedMemory
  {
    public override int RemoveOrphans() => throw new InvalidOperationException("broken");
  }

  // The exit runs from the process's Exited event, where an exception would end SteamBus
  [Test, Timeout(60_000)]
  public async Task AFailedCleanupEndsNeitherTheStartNorTheExit()
  {
    var app = await CreateApp(new BrokenSharedMemory());
    try
    {
      await app.Start(0, "", "", offlineMode: false, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
      Assert.That(app.running, Is.True);
    }
    finally
    {
      await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    }
    Assert.DoesNotThrow(() => app.OnClientExited(0));
  }

  [Test]
  public void StartArgumentsAddTheUpdateCheckBeforeTheLogin()
  {
    Assert.That(SteamClientApp.StartArguments("", false, false), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-login", "" }));
    Assert.That(SteamClientApp.StartArguments("", false, true), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-forcesteamupdate", "-login", "" }));
    Assert.That(SteamClientApp.StartArguments("someone", true, true), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-forcesteamupdate" }));
  }
}
