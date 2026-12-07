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
    mkdir -p "$config"
    exec 3>>"$config/steam.pipe"
    echo $$ > "$config/steam.pid"
    cat "$here/output" >&2
    while :; do sleep 0.2; done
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
    Directory.Delete(scratch, recursive: true);
  }

  static async Task<SteamClientApp> CreateApp()
  {
    var tools = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus", "tools")).FullName;
    return new SteamClientApp(new DisplayManager(startHeadless: false), await DepotConfigStore.CreateAsync([]), await DepotConfigStore.CreateAsync([tools]));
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

  [Test]
  public void StartArgumentsAddTheUpdateCheckBeforeTheLogin()
  {
    Assert.That(SteamClientApp.StartArguments("", false, false), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-login", "" }));
    Assert.That(SteamClientApp.StartArguments("", false, true), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-forcesteamupdate", "-login", "" }));
    Assert.That(SteamClientApp.StartArguments("someone", true, true), Is.EqualTo(new[] { "-srt-logger-opened", "-silent", "-forcesteamupdate" }));
  }
}
