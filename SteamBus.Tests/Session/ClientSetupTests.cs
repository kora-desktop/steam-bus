using System.Runtime.InteropServices;
using Playtron.Plugin;
using Steam.Config;
using Xdg.Directories;

namespace SteamBus.Tests.Session;

// In this namespace for PrivateHome: an update writes the client's depot config.
public class ClientSetupTests
{
  static readonly DateTime Now = new(2026, 12, 3, 16, 0, 0, DateTimeKind.Utc);

  // The 32-bit client's download of a fresh install, up to the bootstrapper installing it
  static readonly string[] FirstDownloadUntilInstalling = [
    "[2026-12-03 10:46:59] Downloaded new manifest: /steam_client_ubuntu12 version 1792618285, installed version 0, existing pending version 0",
    "[2026-12-03 10:47:00] Downloading update (3,107 of 504,927 KB)...",
    "[2026-12-03 10:47:00] Set status message: Downloading update (3,107 of 504,927 KB)...",
    "[2026-12-03 10:47:19] Downloading update (504,927 of 504,927 KB)...",
    "[2026-12-03 10:47:19] Download Complete.",
    "[2026-12-03 10:47:19] Extracting package...",
    "[2026-12-03 10:47:37] Installing update...",
  ];

  // What the bootstrapper still printed after the client we started was killed (12-03 on a laptop, exit 137)
  static readonly string[] BootstrapperAfterKill = [
    "[2026-12-03 10:47:43] Cleaning up...",
    "[2026-12-03 10:47:43] Update complete, launching...",
    "UpdateUI: skip show logo",
    "[2026-12-03 10:47:43] Shutdown",
    "[2026-12-03 10:47:44] No more messages are expected - exiting",
  ];

  // The 64-bit client's download, printed by the client started again
  static readonly string[] SecondDownload = [
    "[2026-10-28 11:54:25] Downloaded new manifest: /steam_client_steamrt64 version 1792618285, installed version 0, existing pending version 0",
    "[2026-10-28 11:54:26] Downloading update (9,995 of 424,455 KB)...",
    "[2026-10-28 11:54:26] Set status message: Downloading update (9,995 of 424,455 KB)...",
  ];

  [Test]
  public void AnOpenWithAnUpToDateClientDoesNotStartIt()
  {
    Assert.That(ClientSetup.Need(false, false, false, true, ClientVersionState.Unknown, Now.AddHours(-1), Now), Is.EqualTo(ClientSetupNeed.RecentlyChecked));
  }

  [TestCase(true, ClientVersionState.Unknown, true)]
  [TestCase(true, ClientVersionState.Outdated, true)]
  [TestCase(true, ClientVersionState.UpToDate, false)]
  [TestCase(false, ClientVersionState.Unknown, false)]
  public void TheUpdateCheckIsForcedForAnInstalledClientThatIsNotKnownCurrent(bool installed, ClientVersionState version, bool forced)
  {
    Assert.That(ClientSetup.ForceUpdateCheck(installed, version), Is.EqualTo(forced));
  }

  [TestCase(true, ClientVersionState.Unknown, false)]
  [TestCase(true, ClientVersionState.UpToDate, true)]
  [TestCase(true, ClientVersionState.Outdated, true)]
  [TestCase(false, ClientVersionState.Unknown, true)]
  public void OnlyAnAnsweredVersionCheckLetsAnUnchangedClientCountAsChecked(bool installed, ClientVersionState version, bool counts)
  {
    Assert.That(ClientSetup.CheckProvesCurrent(installed, version), Is.EqualTo(counts));
  }

  [Test]
  public void AnOpenWithARunningClientLeavesItRunning()
  {
    Assert.That(ClientSetup.Need(false, false, true, true, ClientVersionState.Unknown, null, Now), Is.EqualTo(ClientSetupNeed.ClientRunning));
  }

  [Test]
  public void AnOpenWithNoClientRunsSetupOnce()
  {
    Assert.That(ClientSetup.Need(false, false, false, false, ClientVersionState.Unknown, null, Now), Is.EqualTo(ClientSetupNeed.Run));
    // Opening the page again while that setup runs does not start another
    Assert.That(ClientSetup.Need(true, true, true, false, ClientVersionState.Unknown, null, Now), Is.EqualTo(ClientSetupNeed.AlreadyRunning));
    Assert.That(ClientSetup.Need(false, true, true, false, ClientVersionState.Unknown, null, Now), Is.EqualTo(ClientSetupNeed.Updating));
  }

  [TestCase(-7.0, true, ClientSetupNeed.Run)]
  [TestCase(-1.0, false, ClientSetupNeed.Run)]
  [TestCase(1.0, true, ClientSetupNeed.Run)]
  [TestCase(-5.9, true, ClientSetupNeed.RecentlyChecked)]
  public void OnlyARecentCheckOfAnInstalledClientCounts(double hoursAgo, bool installed, ClientSetupNeed need)
  {
    Assert.That(ClientSetup.Need(false, false, false, installed, ClientVersionState.Unknown, Now.AddHours(hoursAgo), Now), Is.EqualTo(need));
  }

  [Test]
  public void TheCheckIsRecordedAndForgotten()
  {
    var stamp = Path.Join(Directory.CreateTempSubdirectory("steambus-check-").FullName, "steam", "last-check");
    Assert.That(ClientSetup.LastChecked(stamp), Is.Null);

    ClientSetup.MarkChecked(stamp, Now);
    Assert.That(ClientSetup.LastChecked(stamp), Is.EqualTo(Now));

    ClientSetup.ForgetCheck(stamp);
    Assert.That(ClientSetup.LastChecked(stamp), Is.Null);
  }

  [Test]
  public void OnlyAClientWithItsLibraryIsInstalled()
  {
    var root = Directory.CreateTempSubdirectory("steambus-root-").FullName;
    // The bootstrapper alone
    Directory.CreateDirectory(Path.Join(root, "ubuntu12_32"));
    File.WriteAllText(Path.Join(root, "ubuntu12_32", "steam"), "");
    Assert.That(ClientSetup.IsInstalled(root), Is.False);

    Directory.CreateDirectory(Path.Join(root, "ubuntu12_64"));
    File.WriteAllText(Path.Join(root, "ubuntu12_64", "steamclient.so"), "");
    Assert.That(ClientSetup.IsInstalled(root), Is.True);
  }

  sealed record Signal(string Kind, uint Step = 0, uint Steps = 0, string Error = "");

  static async Task<(SteamClientApp, List<Signal>)> NewApp(bool defer)
  {
    var tools = Directory.CreateDirectory(Path.Join(BaseDirectory.DataHome, "steambus", "tools")).FullName;
    var store = await DepotConfigStore.CreateAsync([]);
    var toolsStore = await DepotConfigStore.CreateAsync([tools]);
    // The display is only used to start the client, which these tests never do
    var app = new SteamClientApp(null!, store, toolsStore)
    {
      UpdateSteps = new(Architecture.X64),
      UpdateExitGrace = TimeSpan.FromMilliseconds(200),
      DeferCompletionAfterExit = defer,
    };
    var signals = new List<Signal>();
    app.OnDependencyInstallStepChanged = step => signals.Add(new Signal("step", step.step, step.steps));
    app.OnDependencyInstallCompleted = _ => signals.Add(new Signal("completed"));
    app.OnDependencyInstallFailed = failed => signals.Add(new Signal("failed", Error: failed.error));
    return (app, signals);
  }

  static async Task<(SteamClientApp, List<Signal>)> Updating(bool defer)
  {
    var (app, signals) = await NewApp(defer);
    foreach (var line in FirstDownloadUntilInstalling) app.OnClientOutput(line);
    Assert.That(app.updating, Is.True);
    return (app, signals);
  }

  static async Task Settled(TaskCompletionSource ended)
  {
    await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10)));
    Assert.That(ended.Task.IsCompleted, Is.True, "The update was never settled");
  }

  [Test]
  public async Task AClientKilledWhileInstallingWhoseUpdateFinishesHasNotFailed()
  {
    var (app, signals) = await Updating(defer: false);
    var ended = app.updateEndedTask!;

    app.OnClientExited(137);
    foreach (var line in BootstrapperAfterKill) app.OnClientOutput(line);
    await Settled(ended);

    Assert.That(ended.Task.IsCompletedSuccessfully, Is.True);
    Assert.That(app.UpdateInstalledBeforeExit, Is.True);
    Assert.That(signals.Select(s => s.Kind), Is.EqualTo(new[] { "step", "completed" }));
  }

  [Test]
  public async Task ASetupStartsTheClientAgainAfterAKillAndCountsTheNextDownloadAsStepTwo()
  {
    var (app, signals) = await Updating(defer: true);
    var ended = app.updateEndedTask!;

    app.OnClientExited(137);
    foreach (var line in BootstrapperAfterKill) app.OnClientOutput(line);
    await Settled(ended);

    // The setup reports completion itself once the client it starts again is done
    Assert.That(app.UpdateInstalledBeforeExit, Is.True);
    Assert.That(signals.Select(s => s.Kind), Is.EqualTo(new[] { "step" }));

    foreach (var line in SecondDownload) app.OnClientOutput(line);
    Assert.That(signals.Last(), Is.EqualTo(new Signal("step", 2, 2)));
  }

  [Test]
  public async Task AClientThatExitsBeforeItsUpdateIsInstalledFails()
  {
    var (app, signals) = await Updating(defer: true);
    var ended = app.updateEndedTask!;

    app.OnClientExited(137);
    await Settled(ended);

    Assert.That(ended.Task.IsCanceled, Is.True);
    Assert.That(app.UpdateInstalledBeforeExit, Is.False);
    Assert.That(signals.Last(), Is.EqualTo(new Signal("failed", Error: DbusErrors.DependencyError)));
  }

  // What a client that was already running printed while a game ran (12-23 on a laptop)
  static readonly string[] BackgroundDownload = [
    "[2026-12-23 10:00:18] Background update loop checking for update. . .",
    "[2026-12-23 10:00:18] Checking for available updates...",
    "[2026-12-23 10:00:18] Downloaded new manifest: /steam_client_steamrt64 version 1797911173, installed version 1797451042, existing pending version 0",
    "[2026-12-23 10:00:18] Downloading update (336 of 233,578 KB)...",
    "[2026-12-23 10:00:24] Downloading update (233,578 of 233,578 KB)...",
    "[2026-12-23 10:00:24] Download complete.",
  ];

  [Test]
  public async Task ARunningClientClosedBeforeItInstalledItsNextVersionHasNotFailed()
  {
    var (app, signals) = await NewApp(defer: false);
    app.OnClientOutput("steam.sh[1]: Running Steam on nixos 26.11 64-bit");
    app.OnClientOutput("Starting steamwebhelper");
    Assert.That(app.running, Is.True);

    foreach (var line in BackgroundDownload) app.OnClientOutput(line);
    Assert.That(app.updating, Is.False);

    app.OnClientExited(0);
    // Longer than an exit in the middle of an update takes to be settled
    await Task.Delay(TimeSpan.FromSeconds(1));
    Assert.That(signals, Is.Empty);

    // The next start installs it before the client runs
    app.OnClientOutput("steam.sh[2]: Running Steam on nixos 26.11 64-bit");
    foreach (var line in FirstDownloadUntilInstalling) app.OnClientOutput(line);
    Assert.That(app.updating, Is.True);
    Assert.That(signals.Select(s => s.Kind), Is.EqualTo(new[] { "step" }));
  }

  [Test]
  public async Task AClientThatExitsAfterItsDownloadFailedReportsADownloadFailure()
  {
    var (app, signals) = await Updating(defer: true);
    var ended = app.updateEndedTask!;

    app.OnClientOutput("[2026-12-03 10:47:50] Error: Download failed: http error 503 (client-download.steampowered.com/client/steam_client_ubuntu12)");
    app.OnClientExited(1);
    await Settled(ended);

    Assert.That(signals.Last(), Is.EqualTo(new Signal("failed", Error: DbusErrors.DownloadFailed)));
  }

  // What the bootstrapper printed with the network down (12-03 on a VM), before it exited with code 0
  static readonly string[] OfflineBootstrapper = [
    "[2026-12-03 15:58:48] Downloading manifest: https://client-update.steamstatic.com/steam_client_ubuntu12",
    "[2026-12-03 15:58:49] Download failed: http error 0 (client-update.steamstatic.com/steam_client_ubuntu12)",
    "[2026-12-03 15:58:49] DownloadManifest - exhausted list of download hosts",
    "[2026-12-03 15:58:49] Failed to load manifest",
    "[2026-12-03 15:58:49] Error: Download failed: http error 0",
    "[2026-12-03 15:58:49] Error: Steam needs to be online to update.         Please confirm your network connection and try again.",
    "[2026-12-03 15:58:49] Shutdown",
  ];

  [Test]
  public async Task AClientThatExitsOfflineBeforeAnyUpdateNeedsANetwork()
  {
    var (app, signals) = await NewApp(defer: true);
    Assert.That(app.ExitError, Is.EqualTo(DbusErrors.DependencyError));

    foreach (var line in OfflineBootstrapper) app.OnClientOutput(line);

    // No update started, so the start itself fails with this error rather than reporting a finished setup
    Assert.That(app.updating, Is.False);
    Assert.That(app.ExitError, Is.EqualTo(DbusErrors.NetworkRequired));
    Assert.That(signals, Is.Empty);
  }

  [Test]
  public async Task AnOfflineClientThatExitsDuringItsUpdateNeedsANetwork()
  {
    var (app, signals) = await Updating(defer: true);
    var ended = app.updateEndedTask!;

    foreach (var line in OfflineBootstrapper) app.OnClientOutput(line);
    app.OnClientExited(0);
    await Settled(ended);

    Assert.That(signals.Last(), Is.EqualTo(new Signal("failed", Error: DbusErrors.NetworkRequired)));
  }

  [TestCase("Download failed: http error 0 (client-update.steamstatic.com/steam_client_ubuntu12)", DbusErrors.NetworkRequired)]
  [TestCase("Error: Steam needs to be online to update.", DbusErrors.NetworkRequired)]
  [TestCase("Error: Download failed: http error 503", DbusErrors.DownloadFailed)]
  [TestCase("Download failed: http error 404 (client-update.steamstatic.com/steam_client_ubuntu12)", DbusErrors.DownloadFailed)]
  [TestCase("Downloading update (3,107 of 504,927 KB)...", null)]
  public void ReadsTheBootstrappersDownloadErrors(string line, string? error)
  {
    Assert.That(SteamClientApp.DownloadErrorOf(line), Is.EqualTo(error));
  }

  [Test]
  public void AClientThatExitsBeforeItRunsHasNotStarted()
  {
    var processEnd = new TaskCompletionSource().Task;
    var running = new TaskCompletionSource();
    running.SetCanceled();

    // Its exit cancels the start's tasks, and can do so before the process is seen to end
    Assert.That(SteamClientApp.ExitedBeforeStart(running.Task, processEnd, updating: false), Is.True);
    Assert.That(SteamClientApp.ExitedBeforeStart(processEnd, processEnd, updating: false), Is.True);
    // An update settles its own exit
    Assert.That(SteamClientApp.ExitedBeforeStart(running.Task, processEnd, updating: true), Is.False);
    Assert.That(SteamClientApp.ExitedBeforeStart(Task.CompletedTask, processEnd, updating: false), Is.False);
  }

  [Test]
  public void AClientWhoseFilesAreGoneIsNotAnInstalledDependency()
  {
    var root = Directory.CreateTempSubdirectory("steambus-root-").FullName;
    InstalledAppDescription[] recorded = [new() { AppId = SteamClientApp.STEAM_CLIENT_APP_ID.ToString() }, new() { AppId = "228980" }];

    Assert.That(ClientSetup.Present(recorded, root).Select(app => app.AppId), Is.EqualTo(new[] { "228980" }));

    Directory.CreateDirectory(Path.Join(root, "ubuntu12_32"));
    File.WriteAllText(Path.Join(root, "ubuntu12_32", "steamclient.so"), "");
    Assert.That(ClientSetup.Present(recorded, root), Is.EqualTo(recorded));
  }

  static string InstalledClientRoot(ulong version)
  {
    var root = Directory.CreateTempSubdirectory("steambus-root-").FullName;
    Directory.CreateDirectory(Path.Join(root, "ubuntu12_32"));
    File.WriteAllText(Path.Join(root, "ubuntu12_32", "steamclient.so"), "");
    Directory.CreateDirectory(Path.Join(root, "package"));
    File.WriteAllText(Path.Join(root, "package", "steam_client_ubuntu12.manifest"), $"\"ubuntu12\"\n{{\n\t\"version\" \"{version}\"\n}}\n");
    return root;
  }

  [Test]
  public async Task AnUpdatesRecordIsLoadedAgainAfterARestart()
  {
    await Updating(defer: false);
    var tools = Path.Join(BaseDirectory.DataHome, "steambus", "tools");

    var restarted = await DepotConfigStore.CreateAsync([tools]);

    Assert.That(restarted.GetInstalledAppInfo().Select(info => info.AppId), Does.Contain(SteamClientApp.STEAM_CLIENT_APP_ID.ToString()));
    Assert.That(Path.GetDirectoryName(Path.GetDirectoryName(SteamClientApp.GetManifestDirectory())), Is.EqualTo(tools));
  }

  [Test]
  public async Task AClientRecordedWhereTheStoreNeverLoadedItIsStillInstalled()
  {
    // What SteamBus wrote before: next to the tools folder instead of inside it
    var data = Directory.CreateTempSubdirectory("steambus-data-").FullName;
    var tools = Directory.CreateDirectory(Path.Join(data, "tools")).FullName;
    var old = await DepotConfigStore.CreateAsync([tools]);
    old.EnsureEntryExists(Directory.CreateDirectory(Path.Join(tools, "steam")).FullName, SteamClientApp.STEAM_CLIENT_APP_ID, "Steam");
    old.SetNewVersion(SteamClientApp.STEAM_CLIENT_APP_ID, 1773426488, "public", "english", "linux", []);
    old.Save(SteamClientApp.STEAM_CLIENT_APP_ID);
    Assert.That(File.Exists(Path.Join(data, "appmanifest_769.acf")), Is.True);

    var restarted = await DepotConfigStore.CreateAsync([tools]);
    Assert.That(restarted.GetInstalledAppInfo(), Is.Empty);

    var installed = ClientSetup.Present(restarted.GetInstalledAppInfo(), InstalledClientRoot(1773426488));
    Assert.That(installed.Select(app => app.AppId), Is.EqualTo(new[] { "769" }));
    Assert.That(installed[0].Version, Is.EqualTo("1773426488"));
    Assert.That(installed[0].UpdatePending, Is.False);
    // The old record is left alone
    Assert.That(File.Exists(Path.Join(data, "appmanifest_769.acf")), Is.True);
  }

  [Test]
  public void AnInstalledClientWithNoRecordIsStillInstalled()
  {
    InstalledAppDescription[] others = [new() { AppId = "228980" }];

    var installed = ClientSetup.Present(others, InstalledClientRoot(1792618285));
    Assert.That(installed.Select(app => app.AppId), Is.EqualTo(new[] { "228980", "769" }));
    Assert.That(installed[1].Version, Is.EqualTo("1792618285"));

    // A client with no manifest left in package/ is installed too, of an unknown version
    var noManifest = InstalledClientRoot(1792618285);
    File.Delete(Path.Join(noManifest, "package", "steam_client_ubuntu12.manifest"));
    Assert.That(ClientSetup.Present([], noManifest).Select(app => app.Version), Is.EqualTo(new[] { "" }));
  }

  [Test]
  public void AnInstalledClientWithNoRecordIsListedAsDoneInAFolderThatExists()
  {
    var root = InstalledClientRoot(1792618285);
    File.WriteAllText(Path.Join(root, "package", "steam_client_ubuntu12.manifest"),
      "\"ubuntu12\"\n{\n\t\"version\" \"1792618285\"\n\t\"bins\"\n\t{\n\t\t\"file\" \"bins.zip\"\n\t\t\"size\" \"1000\"\n\t}\n\t\"client\"\n\t{\n\t\t\"file\" \"client.zip\"\n\t\t\"size\" \"234\"\n\t}\n}\n");

    var client = ClientSetup.Present([], root).Single();

    // Playserve takes a size of 0 for a download that is still running
    Assert.That(client.DownloadedBytes, Is.EqualTo(1234UL));
    Assert.That(client.TotalDownloadSize, Is.EqualTo(1234UL));
    Assert.That(client.DiskSize, Is.EqualTo(1234UL));
    // Playserve drops a record whose folder is missing, and a removal deletes the folder: it is SteamBus's, not Steam's
    Assert.That(Directory.Exists(client.InstalledPath), Is.True);
    Assert.That(client.InstalledPath, Is.EqualTo(SteamClientApp.GetManifestDirectory()));
    Assert.That(client.InstalledPath, Is.Not.EqualTo(root));
  }

  [Test]
  public void AnInstalledClientWhoseManifestListsNoSizesIsStillNotEmpty()
  {
    var client = ClientSetup.Present([], InstalledClientRoot(1792618285)).Single();
    Assert.That(client.TotalDownloadSize, Is.GreaterThan(0UL));
    Assert.That(client.DiskSize, Is.GreaterThan(0UL));

    var noManifest = InstalledClientRoot(1792618285);
    File.Delete(Path.Join(noManifest, "package", "steam_client_ubuntu12.manifest"));
    Assert.That(ClientSetup.Present([], noManifest).Single().DiskSize, Is.GreaterThan(0UL));
  }

  [Test]
  public void AClientWithARecordKeepsItsRecord()
  {
    var recorded = new InstalledAppDescription { AppId = "769", Version = "1773426488", LatestVersion = "1792618285", UpdatePending = true };

    Assert.That(ClientSetup.Present([recorded], InstalledClientRoot(1792618285)), Is.EqualTo(new[] { recorded }));
  }

  [Test]
  public void AClientWhoseFilesAreGoneIsNotInstalledWhateverIsRecorded()
  {
    var root = InstalledClientRoot(1773426488);
    Directory.Delete(Path.Join(root, "ubuntu12_32"), recursive: true);

    Assert.That(ClientSetup.Present([new() { AppId = "769" }], root), Is.Empty);
    Assert.That(ClientSetup.Present([], root), Is.Empty);
  }
}
