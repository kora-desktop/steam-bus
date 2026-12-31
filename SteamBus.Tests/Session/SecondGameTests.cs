using System.Diagnostics;
using System.Reflection;
using Playtron.Plugin;
using Steam.Config;
using Steam.Session;
using SteamBus.DBus;
using SteamBus.Tests.Auth;
using SteamKit2;
using Tmds.DBus;
using Xdg.Directories;
using static SteamBus.Tests.Session.SessionHarness;

namespace SteamBus.Tests.Session;

// A second game starts beside one that plays here, on the same Steam client. Steam reports the first as
// playing elsewhere, because this session is not the client's.
[NonParallelizable, System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class SecondGameTests
{
  const uint First = 281200, Second = 1339620, OnAnotherDevice = 730;
  // {"alg":"none"} and {"sub":"1"}: the launch reads whose token it is
  const string Token = "eyJhbGciOiJub25lIn0.eyJzdWIiOiIxIn0.";

  string scratch = "";
  string? savedPath;
  SessionHarness harness = null!;
  SteamClientApp app = null!;
  DBusSteamClient client = null!;
  IPluginLibraryProvider Library => client;

  [SetUp]
  public async Task Start()
  {
    scratch = Directory.CreateTempSubdirectory("steambus-second-game-").FullName;
    var steam = Path.Join(scratch, "steam");
    File.WriteAllText(steam, OwnClientTests.FakeSteam + "\n");
    File.SetUnixFileMode(steam, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    savedPath = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", $"{scratch}:{savedPath}");

    var steamapps = Path.Join(BaseDirectory.DataHome, "steambus-second-game", "steamapps");
    var store = await DepotConfigStore.CreateAsync([steamapps]);
    foreach (var game in new[] { First, Second })
    {
      store.EnsureEntryExists(Directory.CreateDirectory(Path.Join(steamapps, "common", $"{game}")).FullName, game, $"{game}");
      store.SetNewVersion(game, 0, "public", "english", "linux", []);
    }
    var tools = await DepotConfigStore.CreateAsync([Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus", "tools")).FullName]);

    var display = new DisplayManager(startHeadless: false);
    client = new DBusSteamClient(new ObjectPath("/test/steam"), store, tools, display, new QrSignInTests.OfflineNetwork());
    app = new SteamClientApp(display, store, tools);
    harness = await Create();
    await harness.LogOn();
    harness.Session.GetLogonDetails().AccessToken = Token;
    Set(harness.Session.SteamClient, "SteamID", new SteamID(1, EUniverse.Public, EAccountType.Individual));
    harness.SetField("isLoadingLibrary", false);
    // Owned and known already, so no launch asks the fake Steam, which would not answer
    foreach (var game in new[] { First, Second })
    {
      harness.Session.ProviderItemMap[game] = new ProviderItem { id = $"{game}" };
      harness.Session.AppInfo[game] = new KeyValue("appinfo") { Children = { new KeyValue("depots") } };
    }
    Set(client, "session", harness.Session);
    Set(client, "steamClientApp", app);
    Set(client, "isOnline", true);

    await app.Start(0, "", "", offlineMode: true, waitForUi: false).WaitAsync(TimeSpan.FromSeconds(20));
    // Off the client's output thread, which the start resumes on
    await Task.Delay(200);
    Set(app, "isLoggedIn", true);
  }

  [TearDown]
  public async Task Stop()
  {
    await app.ShutdownSteamWithTimeoutAsync(TimeSpan.FromSeconds(10));
    await harness.DisposeAsync();
    Environment.SetEnvironmentVariable("PATH", savedPath);
    Directory.Delete(scratch, recursive: true);
  }

  static void Set(object target, string name, object value)
  {
    const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    for (var type = target.GetType(); type != null; type = type.BaseType)
    {
      if (type.GetField(name, any) is FieldInfo field) { field.SetValue(target, value); return; }
      if (type.GetProperty(name, any | BindingFlags.DeclaredOnly) is PropertyInfo property) { property.SetValue(target, value); return; }
    }
    Assert.Fail($"{target.GetType()} has no {name}");
  }

  async Task Launch(uint game) =>
    Assert.That(await Library.PreLaunchHookAsync($"{game}", false).WaitAsync(TimeSpan.FromSeconds(20)), Is.Empty);

  async Task SteamReports(uint game)
  {
    harness.Post(PlayingState(game, blocked: true));
    await WaitUntil(() => harness.Session.playingAppID == game, $"Steam reports {game} playing");
  }

  async Task Refused(uint game)
  {
    DBusException? refusal = null;
    try { await Launch(game); }
    catch (DBusException e) { refusal = e; }
    Assert.That(refusal?.ErrorName, Is.EqualTo(DbusErrors.PlayingBlocked));
  }

  [Test, Timeout(60_000)]
  public async Task ASecondGameStartsBesideOneThatPlaysHere()
  {
    await Launch(First);
    await SteamReports(First);
    await Launch(Second);
  }

  [Test, Timeout(60_000)]
  public async Task TheClientStaysUntilTheLastGameEnds()
  {
    await Launch(First);
    await Launch(Second);

    await Library.PostLaunchHookAsync($"{Second}");
    await Holds(() => app.running, "the first game keeps its Steam client", 2);

    await Library.PostLaunchHookAsync($"{First}");
    await WaitUntil(() => !app.running, "the client quits after the last game", 15);
  }

  // Playserve runs the post launch hook for a game that did not start as well
  [Test, Timeout(60_000)]
  public async Task ARefusedGameLeavesTheOneThatPlaysItsClient()
  {
    await Launch(First);
    await SteamReports(OnAnotherDevice);
    await Refused(Second);

    await Library.PostLaunchHookAsync($"{Second}");
    await Holds(() => app.running, "the first game keeps its Steam client", 2);
  }

  [Test, Timeout(60_000)]
  public async Task AGameThatJustEndedHoldsUpNoLaunchWhileAnotherPlays()
  {
    await Launch(First);
    await Launch(Second);
    await SteamReports(Second);
    await Library.PostLaunchHookAsync($"{Second}");

    var clock = Stopwatch.StartNew();
    await Launch(Second);
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
  }

  [Test, Timeout(60_000)]
  public async Task AGamePlayedOnAnotherDeviceIsStillRefused()
  {
    await SteamReports(OnAnotherDevice);
    await Refused(Second);
  }
}
