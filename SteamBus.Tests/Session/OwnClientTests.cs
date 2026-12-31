using System.Diagnostics;
using Xdg.Directories;
using static SteamBus.Tests.Session.SessionHarness;

namespace SteamBus.Tests.Session;

// SteamBus stops only the Steam client it runs. Every process here is a shell script named steam (or Xvfb),
// started by the test and stopped by its pid, so no real Steam is touched.
[NonParallelizable, System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class OwnClientTests
{
  // Like Steam's client: writes steam.pid and holds steam.pipe open; `-shutdown` asks the running client to quit
  internal const string FakeSteam = """
    #!/bin/sh
    config="$HOME/.steam"
    if [ "$1" = "-shutdown" ]; then
      [ -e "$config/ignore-shutdown" ] || kill "$(cat "$config/steam.pid")"
      exit 0
    fi
    mkdir -p "$config"
    exec 3>>"$config/steam.pipe"
    echo $$ > "$config/steam.pid"
    echo "Running Steam on fake" >&2
    echo "Steam Runtime Launch Service: steam-runtime-launcher-service is running pid $$" >&2
    while :; do sleep 0.2; done
    """;

  const string FakeXvfb = """
    #!/bin/sh
    while :; do sleep 0.2; done
    """;

  string scratch = "";
  string? savedPath;
  readonly List<Process> started = [];

  static string OurConfig => Path.Join(Environment.GetEnvironmentVariable("HOME"), ".steam");

  [SetUp]
  public void SetUp()
  {
    scratch = Directory.CreateTempSubdirectory("steambus-own-client-").FullName;
    var bin = Directory.CreateDirectory(Path.Join(scratch, "bin")).FullName;
    WriteScript(Path.Join(bin, "steam"), FakeSteam);
    savedPath = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", $"{bin}:{savedPath}");
    if (Directory.Exists(OurConfig)) Directory.Delete(OurConfig, recursive: true);
  }

  [TearDown]
  public void TearDown()
  {
    Environment.SetEnvironmentVariable("PATH", savedPath);
    foreach (var process in started)
    {
      try
      {
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
      }
      catch (InvalidOperationException) { }
    }
    started.Clear();
    Directory.Delete(scratch, recursive: true);
  }

  static void WriteScript(string path, string text)
  {
    File.WriteAllText(path, text + "\n");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
  }

  // Another Steam: a client named steam with its own HOME, e.g. one a workspace runs
  Process StartForeignSteam()
  {
    var home = Directory.CreateDirectory(Path.Join(scratch, $"other-home-{started.Count}")).FullName;
    var script = Path.Join(Directory.CreateDirectory(Path.Join(scratch, $"other-bin-{started.Count}")).FullName, "steam");
    WriteScript(script, FakeSteam);
    return Launch(script, [], home);
  }

  Process Launch(string file, string[] arguments, string? home = null)
  {
    var info = new ProcessStartInfo(file, arguments) { RedirectStandardError = true };
    if (home != null) info.Environment["HOME"] = home;
    var process = Process.Start(info)!;
    started.Add(process);
    return process;
  }

  static async Task<SteamClientApp> CreateApp(double previousClientExitSeconds = 45)
  {
    var tools = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus", "tools")).FullName;
    return new SteamClientApp(new DisplayManager(startHeadless: false), await DepotConfigStore.CreateAsync([]), await DepotConfigStore.CreateAsync([tools]))
    {
      PreviousClientExitTimeout = TimeSpan.FromSeconds(previousClientExitSeconds),
    };
  }

  async Task<Process> StartOurs(SteamClientApp app)
  {
    await app.Start(0, "", "", offlineMode: true, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
    await WaitUntil(() => SteamClientApp.RootClientId() != null, "our client writes steam.pid", 5);
    var ours = Process.GetProcessById(SteamClientApp.RootClientId()!.Value);
    started.Add(ours);
    return ours;
  }

  static string Name(Process process) => File.ReadAllText($"/proc/{process.Id}/comm").Trim();

  [Test, Timeout(60_000)]
  public async Task OurClientStartsUnableToPlaySound()
  {
    var ours = await StartOurs(await CreateApp());

    var environment = File.ReadAllText($"/proc/{ours.Id}/environ").Split('\0');
    Assert.That(environment, Is.SupersetOf(new[]
    {
      "PULSE_SINK=steambus-no-output",
      "PULSE_PROP=node.dont-fallback=true",
      "ALSA_CONFIG_PATH=/dev/null",
      "SDL_AUDIO_DRIVER=dummy",
      "SDL_AUDIODRIVER=dummy",
    }));
  }

  [TestCase("PULSE_SERVER")]
  [TestCase("PULSE_SOURCE")]
  public void OurClientCanStillRecordForSteamVoice(string variable)
  {
    var startInfo = new ProcessStartInfo("steam");
    var before = startInfo.Environment.TryGetValue(variable, out var value) ? value : null;
    SteamClientApp.SilencePlayback(startInfo);

    Assert.That(startInfo.Environment.TryGetValue(variable, out var after) ? after : null, Is.EqualTo(before));
  }

  [Test, Timeout(60_000)]
  public async Task AnotherSteamSurvivesStartAndShutdown()
  {
    var foreign = StartForeignSteam();
    await WaitUntil(() => File.Exists(Path.Join(scratch, "other-home-0", ".steam", "steam.pid")), "the other client runs", 5);
    Assert.That(Name(foreign), Is.EqualTo("steam"));

    var app = await CreateApp();
    var ours = await StartOurs(app);
    Assert.That(foreign.HasExited, Is.False, "starting our client leaves the other one running");
    Assert.That(app.OwnClientProcesses().Select(p => p.Id), Does.Contain(ours.Id).And.Not.Contain(foreign.Id));

    await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    await WaitUntil(() => ours.HasExited, "our client quits", 5);
    Assert.That(foreign.HasExited, Is.False, "shutting down our client leaves the other one running");
    Assert.That(app.running, Is.False);
  }

  [Test, Timeout(60_000)]
  public async Task OurClientIsStoppedWhenItIgnoresShutdown()
  {
    var foreign = StartForeignSteam();
    var app = await CreateApp();
    var ours = await StartOurs(app);
    File.WriteAllText(Path.Join(OurConfig, "ignore-shutdown"), "");

    var forced = await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(1));
    Assert.That(forced, Is.True, "the client was stopped after the timeout");
    await WaitUntil(() => ours.HasExited, "our client is stopped", 10);
    Assert.That(foreign.HasExited, Is.False);
  }

  // A client still running from our Steam root, e.g. left by an earlier SteamBus, is ours
  [Test, Timeout(60_000)]
  public async Task LeftoverClientOnOurRootIsStoppedBeforeStart()
  {
    var foreign = StartForeignSteam();
    var leftover = Launch(Path.Join(scratch, "bin", "steam"), []);
    await WaitUntil(() => SteamClientApp.RootClientId() == leftover.Id, "the leftover holds our steam.pipe", 5);

    var app = await CreateApp();
    var ours = await StartOurs(app);
    Assert.That(leftover.HasExited, Is.True, "the leftover client is stopped");
    Assert.That(ours.Id, Is.Not.EqualTo(leftover.Id));
    Assert.That(foreign.HasExited, Is.False);

    await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    await WaitUntil(() => ours.HasExited, "our client quits", 5);
  }

  // Like steam.sh, a pid in steam.pid counts only while its process holds our pipe
  [Test, Timeout(60_000)]
  public async Task RecycledPidInOurPidFileIsNotOurs()
  {
    var foreign = StartForeignSteam();
    await WaitUntil(() => File.Exists(Path.Join(scratch, "other-home-0", ".steam", "steam.pid")), "the other client runs", 5);
    Directory.CreateDirectory(OurConfig);
    File.WriteAllText(Path.Join(OurConfig, "steam.pid"), $"{foreign.Id}\n");

    Assert.That(SteamClientApp.RootClientId(), Is.Null);
    var app = await CreateApp();
    Assert.That(app.OwnClientProcesses(), Is.Empty);
    Assert.That(app.RunSteamShutdown(), Is.False, "nothing of ours to shut down");

    var ours = await StartOurs(app);
    Assert.That(foreign.HasExited, Is.False);
    await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    await WaitUntil(() => ours.HasExited, "our client quits", 5);
    Assert.That(foreign.HasExited, Is.False);
  }

  [Test, Timeout(60_000)]
  public async Task OnlyAnXvfbOnOurDisplayIsOurs()
  {
    var bin = Directory.CreateDirectory(Path.Join(scratch, "xvfb")).FullName;
    var xvfb = Path.Join(bin, "Xvfb");
    WriteScript(xvfb, FakeXvfb);
    var locks = Directory.CreateDirectory(Path.Join(scratch, "locks")).FullName;
    var lockFile = Path.Join(locks, ".X97-lock");

    var other = Launch(xvfb, ["-noreset", "-ac", ":98", "-screen", "0", "800x600x24"]);
    await WaitUntil(() => File.Exists($"/proc/{other.Id}/comm") && Name(other) == "Xvfb", "the other display runs", 5);
    File.WriteAllText(lockFile, $"{other.Id,10}\n");
    Assert.That(DisplayManager.LeftoverHeadlessDisplay(locks), Is.Empty);

    var leftover = Launch(xvfb, ["-noreset", "-ac", ":97", "-screen", "0", "800x600x24"]);
    await WaitUntil(() => Name(leftover) == "Xvfb", "the leftover display runs", 5);
    File.WriteAllText(lockFile, $"{leftover.Id,10}\n");
    Assert.That(DisplayManager.LeftoverHeadlessDisplay(locks).Select(p => p.Id), Is.EqualTo(new[] { leftover.Id }));

    var notXvfb = Launch("/bin/sh", ["-c", "sleep 30", "-noreset", "-ac", ":97", "-screen", "0", "800x600x24"]);
    File.WriteAllText(lockFile, $"{notXvfb.Id,10}\n");
    Assert.That(DisplayManager.LeftoverHeadlessDisplay(locks), Is.Empty);
  }

  // A game quit and launched again at once: the quit's shutdown has begun when the launch asks for a client
  [Test, Timeout(60_000)]
  public async Task ALaunchDuringAQuitsShutdownStartsANewClient()
  {
    var app = await CreateApp();
    var first = await StartOurs(app);
    // Off the client's output thread, which StartOurs resumes on: the game ran and quit long after its client started
    await Task.Delay(200);

    var quit = app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    await app.Start(0, "", "", offlineMode: true, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));

    Assert.That(first.HasExited, Is.True);
    Assert.That(app.running, Is.True);
    await WaitUntil(() => SteamClientApp.RootClientId() is int id && id != first.Id, "the new client writes steam.pid", 5);
    started.Add(Process.GetProcessById(SteamClientApp.RootClientId()!.Value));
    Assert.That(await quit.WaitAsync(TimeSpan.FromSeconds(10)), Is.False);
  }

  [Test, Timeout(60_000)]
  public async Task ALaunchBeforeAQuitsShutdownBeginsKeepsTheClient()
  {
    var app = await CreateApp();
    var ours = await StartOurs(app);

    var shutdown = app.RequestShutdown();
    await app.WaitForPreviousClient().WaitAsync(TimeSpan.FromSeconds(5));
    Assert.That(shutdown.IsCancellationRequested, Is.True);

    Assert.That(await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10), shutdown), Is.False);
    Assert.That(ours.HasExited, Is.False);
    Assert.That(app.running, Is.True);
  }

  [Test, Timeout(60_000)]
  public async Task ALaunchGivesUpOnAClientThatNeverExitsAndSaysSo()
  {
    var app = await CreateApp(previousClientExitSeconds: 0.5);
    var ours = await StartOurs(app);
    File.WriteAllText(Path.Join(OurConfig, "ignore-shutdown"), "");

    var quit = app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(3));
    Tmds.DBus.DBusException? error = null;
    try
    {
      await app.Start(0, "", "", offlineMode: true, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
    }
    catch (Tmds.DBus.DBusException e)
    {
      error = e;
    }

    Assert.That(error?.ErrorName, Is.EqualTo(DbusErrors.Timeout));
    Assert.That(error.ErrorMessage, Does.Contain("previous Steam client did not exit"));
    // The quit still stops it in the end
    Assert.That(await quit.WaitAsync(TimeSpan.FromSeconds(20)), Is.True);
    Assert.That(ours.HasExited, Is.True);
  }
}
