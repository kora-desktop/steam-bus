using System.Runtime.InteropServices;

namespace SteamBus.Tests;

/// <summary>
/// Moves a game between two libraries in a temporary folder: whatever goes wrong, one whole copy stays.
/// </summary>
public class MoveInstalledAppTests
{
  const uint App = 2321470;
  const uint OtherApp = 70;
  const UnixFileMode ReadOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserExecute;
  static readonly DateTime Written = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

  string dir = "";
  string from = "";
  string to = "";
  string game = "";
  string moved = "";
  DepotConfigStore store = null!;
  readonly List<string> completed = [];
  readonly List<string> failed = [];

  [SetUp]
  public async Task InstallGame()
  {
    dir = Directory.CreateTempSubdirectory("steambus-move-").FullName;
    from = Path.Join(dir, "first", "steamapps");
    to = Path.Join(dir, "second", "steamapps");
    game = Path.Join(from, "common", "Game");
    moved = Path.Join(to, "common", "Game");
    Directory.CreateDirectory(Path.Join(to, "common"));

    Write(Path.Join(game, "game.bin"), "the whole game");
    Write(Path.Join(game, "saves", "slot1.dat"), "the newest save");
    WriteManifest(from, App);

    store = await DepotConfigStore.CreateAsync([from]);
    completed.Clear();
    failed.Clear();
  }

  [TearDown]
  public void RemoveDir()
  {
    Disk.FlushDrive = Disk.SyncDrive;
    foreach (var folder in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
      if (new DirectoryInfo(folder).LinkTarget == null)
        File.SetUnixFileMode(folder, ReadOnlyFolder | UnixFileMode.UserWrite);
    Directory.Delete(dir, true);
  }

  static void WriteManifest(string library, uint app) =>
    File.WriteAllText(Manifest(library, app), $$"""
      "AppState"
      {
        "appid" "{{app}}"
        "StateFlags" "4"
        "installdir" "Game"
      }
      """);

  static string Manifest(string library, uint app = App) => Path.Join(library, $"appmanifest_{app}.acf");
  static string ExtraManifest(string library) => Path.Join(library, $"appmanifest_{App}.extra.acf");

  static void Write(string path, string content, DateTime? written = null)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
    File.SetLastWriteTimeUtc(path, written ?? Written);
  }

  void Move(string? destination = null, Action<double>? onProgress = null) =>
    store.MoveInstalledApp(App, destination ?? moved,
      (progressed) => onProgress?.Invoke(progressed.progress),
      (done) => completed.Add(done.installFolder),
      (error) => failed.Add(error.error));

  static string[] MoveFolders(string library, string use) =>
    Directory.GetDirectories(Path.Join(library, "common"), $".steambus-move-{use}*");

  // Runs before each time the move waits for a drive, with the folder it waits for
  static void OnFlush(Action<string> action) =>
    Disk.FlushDrive = (folder) =>
    {
      action(folder);
      Disk.SyncDrive(folder);
    };

  void Cancel() => store.CancelMoveInstalledApp(App).Wait();

  static void AssertGameIn(string folder)
  {
    Assert.Multiple(() =>
    {
      Assert.That(Path.Join(folder, "game.bin"), Does.Exist);
      Assert.That(Path.Join(folder, "saves", "slot1.dat"), Does.Exist);
    });
    Assert.Multiple(() =>
    {
      Assert.That(File.ReadAllText(Path.Join(folder, "game.bin")), Is.EqualTo("the whole game"));
      Assert.That(File.ReadAllText(Path.Join(folder, "saves", "slot1.dat")), Is.EqualTo("the newest save"));
    });
  }

  async Task AssertMoved()
  {
    AssertGameIn(moved);
    var afterRestart = await DepotConfigStore.CreateAsync([from, to]);
    Assert.Multiple(() =>
    {
      Assert.That(failed, Is.Empty);
      Assert.That(completed, Is.EqualTo(new[] { moved }));
      Assert.That(store.GetInstallDirectory(App), Is.EqualTo(moved));
      Assert.That(afterRestart.GetInstallDirectory(App), Is.EqualTo(moved));
      Assert.That(Manifest(from), Does.Not.Exist);
      Assert.That(ExtraManifest(to), Does.Exist);
      Assert.That(MoveFolders(to, "new"), Is.Empty);
    });
  }

  void AssertNotMoved(bool hasManifest = false)
  {
    AssertGameIn(game);
    Assert.Multiple(() =>
    {
      Assert.That(completed, Is.Empty);
      Assert.That(failed, Has.Count.EqualTo(1));
      Assert.That(store.GetInstallDirectory(App), Is.EqualTo(game));
      Assert.That(Manifest(from), Does.Exist);
      Assert.That(ExtraManifest(from), Does.Exist);
      Assert.That(Directory.GetFiles(to), Is.EqualTo(hasManifest ? new[] { Manifest(to) } : []));
      Assert.That(MoveFolders(to, ""), Is.Empty);
      Assert.That(MoveFolders(from, ""), Is.Empty);
    });
  }

  [Test]
  public async Task AMoveTakesTheWholeGame()
  {
    var program = Path.Join(game, "game.bin");
    var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    File.SetUnixFileMode(program, mode);
    Directory.CreateDirectory(Path.Join(game, "empty"));

    Move();

    await AssertMoved();
    Assert.Multiple(() =>
    {
      Assert.That(File.GetUnixFileMode(Path.Join(moved, "game.bin")), Is.EqualTo(mode));
      Assert.That(File.GetLastWriteTimeUtc(Path.Join(moved, "game.bin")), Is.EqualTo(Written));
      Assert.That(Path.Join(moved, "empty"), Does.Exist);
      Assert.That(game, Does.Not.Exist);
      Assert.That(MoveFolders(from, ""), Is.Empty);
    });
  }

  [Test]
  public async Task AnOldFolderThatCannotBeRemovedLeavesTheNewCopyAlone()
  {
    File.SetUnixFileMode(Path.Join(game, "saves"), ReadOnlyFolder);

    Move();

    await AssertMoved();
  }

  // After a power cut a file can have its size and write time, and nothing in it
  [TestCase("Game")]
  [TestCase(".steambus-move-new-2321470-Game")]
  public async Task AFileOfAnEarlierMoveIsNotTrusted(string folder)
  {
    var size = "the whole game".Length;
    Write(Path.Join(to, "common", folder, "game.bin"), new string('\0', size));

    Move();

    await AssertMoved();
    Assert.That(Directory.GetDirectories(Path.Join(to, "common")), Is.EqualTo(new[] { moved }));
  }

  // The older saves are those of the same game that was played on another computer
  [TestCase("saves/slot1.dat", "a newer save", 1)]
  [TestCase("saves/slot1.dat", "the new", 0)]
  [TestCase("saves/slot1.dat", "an older  save", -1)]
  [TestCase("saves/slot1.dat", "the oldest save", -1)]
  [TestCase("notes.txt", "only here", -1)]
  public async Task WhatTheNewCopyLacksIsKeptBesideIt(string file, string content, int days)
  {
    WriteManifest(to, App);
    Write(Path.Join(moved, file), content, Written.AddDays(days));
    // One from an earlier move
    Directory.CreateDirectory($"{moved} (before the move)");

    Move();

    await AssertMoved();
    Assert.That(MoveFolders(to, "replaced"), Is.Empty);
    Assert.That(File.ReadAllText(Path.Join($"{moved} 2 (before the move)", file)), Is.EqualTo(content));
  }

  [Test]
  public async Task AMoveIsDoneEvenIfWhatWasThereCannotBeRenamed()
  {
    WriteManifest(to, App);
    Write(Path.Join(moved, "notes.txt"), "only here");
    // After the switch: "common" may no longer be written to
    OnFlush((folder) => { if (folder == from) File.SetUnixFileMode(Path.Join(to, "common"), ReadOnlyFolder); });

    Move();

    await AssertMoved();
    Assert.That(File.ReadAllText(Path.Join(MoveFolders(to, "replaced").Single(), "notes.txt")), Is.EqualTo("only here"));
  }

  [Test]
  public void AFailedMoveLeavesTheDestinationAsItWas()
  {
    var newer = Path.Join(moved, "saves", "slot1.dat");
    WriteManifest(to, App);
    Write(newer, "a newer save", Written.AddDays(1));
    File.SetUnixFileMode(Path.Join(game, "game.bin"), UnixFileMode.None);

    Move();

    File.SetUnixFileMode(Path.Join(game, "game.bin"), UnixFileMode.UserRead);
    AssertNotMoved(hasManifest: true);
    Assert.That(Directory.GetFiles(moved, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { newer }));
    Assert.That(File.ReadAllText(newer), Is.EqualTo("a newer save"));
  }

  [Test]
  public void ACancelledMoveLeavesTheDestinationAsItWas()
  {
    var notOurs = Path.Join(moved, "notes.txt");
    WriteManifest(to, App);
    Write(notOurs, "not ours");

    Move(onProgress: (_) => Cancel());

    AssertNotMoved(hasManifest: true);
    Assert.Multiple(() =>
    {
      Assert.That(failed, Is.EqualTo(new[] { DbusErrors.MoveItemCancelled }));
      Assert.That(Directory.GetFileSystemEntries(moved), Is.EqualTo(new[] { notOurs }));
    });
  }

  [Test]
  public async Task ACancelAfterTheSwitchChangesNothing()
  {
    Move(onProgress: (_) => { if (!File.Exists(Manifest(from))) Cancel(); });

    await AssertMoved();
  }

  [Test]
  public void AManifestThatCannotBeRemovedKeepsTheOldCopy()
  {
    File.SetUnixFileMode(from, ReadOnlyFolder);

    Move();

    AssertNotMoved();
    Assert.That(moved, Does.Not.Exist);
  }

  [Test]
  public void AFileWrittenDuringTheMoveIsNotLost()
  {
    var late = Path.Join(game, "saves", "slot2.dat");

    Move(onProgress: (_) => Write(late, "saved during the move"));

    AssertNotMoved();
    Assert.Multiple(() =>
    {
      Assert.That(late, Does.Exist);
      Assert.That(moved, Does.Not.Exist);
    });
  }

  [Test]
  public async Task AFileWrittenAfterTheCheckIsBroughtOver()
  {
    Write(Path.Join(game, "settings.ini"), "low");
    OnFlush((folder) =>
    {
      if (folder != to) return;
      Write(Path.Join(game, "saves", "slot2.dat"), "a late save");
      Write(Path.Join(game, "settings.ini"), "max", Written.AddSeconds(1));
    });

    Move();

    await AssertMoved();
    Assert.Multiple(() =>
    {
      Assert.That(File.ReadAllText(Path.Join(moved, "saves", "slot2.dat")), Is.EqualTo("a late save"));
      Assert.That(File.ReadAllText(Path.Join(moved, "settings.ini")), Is.EqualTo("max"));
      Assert.That(MoveFolders(from, ""), Is.Empty);
    });
  }

  [Test]
  public async Task ALateFileThatCannotBeBroughtOverStays()
  {
    var late = Path.Join(game, "saves", "slot2.dat");
    OnFlush((folder) =>
    {
      if (folder != to) return;
      Write(late, "a late save");
      File.SetUnixFileMode(late, UnixFileMode.None);
    });

    Move();

    await AssertMoved();
    Assert.That(MoveFolders(from, "old"), Has.Length.EqualTo(1));
    Assert.That(Path.Join(MoveFolders(from, "old")[0], "saves", "slot2.dat"), Does.Exist);
  }

  [Test]
  public async Task ALateFileThatIsStillBeingWrittenStays()
  {
    var late = Path.Join("saves", "slot2.dat");
    OnFlush((folder) =>
    {
      if (folder == to) Write(Path.Join(game, late), "a la");
      // The late file has been copied, but has not got its name yet
      if (folder == Path.Join(moved, "saves")) Write(Path.Join(MoveFolders(from, "old")[0], late), "a late save");
    });

    Move();

    await AssertMoved();
    Assert.Multiple(() =>
    {
      Assert.That(Directory.GetFiles(Path.Join(moved, "saves")), Is.EqualTo(new[] { Path.Join(moved, "saves", "slot1.dat") }));
      Assert.That(File.ReadAllText(Path.Join(MoveFolders(from, "old")[0], late)), Is.EqualTo("a late save"));
    });
  }

  [Test]
  public async Task AnotherAppAtTheDestinationIsLeftAlone()
  {
    WriteManifest(to, OtherApp);
    Write(Path.Join(moved, "other.bin"), "another game");
    var progressed = false;

    Move(onProgress: (_) => progressed = true);

    AssertGameIn(game);
    var afterRestart = await DepotConfigStore.CreateAsync([from, to]);
    Assert.Multiple(() =>
    {
      Assert.That(progressed, Is.False);
      Assert.That(completed, Is.Empty);
      Assert.That(failed, Has.Count.EqualTo(1));
      Assert.That(Directory.GetFileSystemEntries(moved), Is.EqualTo(new[] { Path.Join(moved, "other.bin") }));
      Assert.That(afterRestart.GetInstallDirectory(App), Is.EqualTo(game));
      Assert.That(afterRestart.GetInstallDirectory(OtherApp), Is.EqualTo(moved));
      Assert.That(MoveFolders(to, ""), Is.Empty);
    });
  }

  // The names of the game's files, but older and with other contents
  [TestCase(false)]
  [TestCase(true)]
  public void AFolderOfThePersonIsLeftAlone(bool arrivesDuringTheCopy)
  {
    var (file, save) = (Path.Join(moved, "game.bin"), Path.Join(moved, "saves", "slot1.dat"));
    void WriteOwnFolder()
    {
      Write(file, "my own", Written.AddDays(-1));
      Write(save, "my own too", Written.AddDays(-1));
    }
    if (!arrivesDuringTheCopy) WriteOwnFolder();
    var progressed = false;

    Move(onProgress: (_) =>
    {
      if (!progressed && arrivesDuringTheCopy) WriteOwnFolder();
      progressed = true;
    });

    AssertNotMoved();
    Assert.Multiple(() =>
    {
      Assert.That(progressed, Is.EqualTo(arrivesDuringTheCopy));
      Assert.That(failed[0], Does.Contain(moved));
      Assert.That(File.ReadAllText(file), Is.EqualTo("my own"));
      Assert.That(File.ReadAllText(save), Is.EqualTo("my own too"));
    });
  }

  [Test]
  public void AFolderOfThePersonWithOnlyFoldersIsLeftAlone()
  {
    var folder = Path.Join(moved, "screenshots", "2025");
    Directory.CreateDirectory(folder);

    Move();

    AssertNotMoved();
    Assert.That(folder, Does.Exist);
  }

  // The second app starts to move while the first is copied. Either all of it is done meanwhile, or only its start
  [TestCase(true)]
  [TestCase(false)]
  public async Task TwoAppsWithOneFolderNameDoNotMix(bool waits)
  {
    var third = Path.Join(dir, "third", "steamapps");
    var otherGame = Path.Join(third, "common", "Game");
    Write(Path.Join(otherGame, "other.bin"), "another game");
    WriteManifest(third, OtherApp);
    await store.ReloadApps(third);

    Task? other = null;
    var hasStarted = false;
    var limit = TimeSpan.FromSeconds(20);
    var firstIsDone = new ManualResetEventSlim();
    Move(onProgress: (_) =>
    {
      if (other != null) return;
      var started = new ManualResetEventSlim();
      other = Task.Run(() => store.MoveInstalledApp(OtherApp, moved,
        (_) => { started.Set(); if (!waits) firstIsDone.Wait(limit); }, (_) => { }, (_) => { }));
      hasStarted = waits ? other.Wait(limit) : started.Wait(limit);
    });
    firstIsDone.Set();
    Assert.That(hasStarted && other!.Wait(limit), Is.True);

    var library = await DepotConfigStore.CreateAsync([from, to, third]);
    var folder = library.GetInstallDirectory(App)!;
    var otherFolder = library.GetInstallDirectory(OtherApp)!;
    AssertGameIn(folder);
    Assert.Multiple(() =>
    {
      Assert.That(File.ReadAllText(Path.Join(otherFolder, "other.bin")), Is.EqualTo("another game"));
      Assert.That(folder, Is.EqualTo(waits ? game : moved));
      Assert.That(otherFolder, Is.EqualTo(waits ? moved : otherGame));
      Assert.That(MoveFolders(to, ""), Is.Empty);
    });
  }

  [Test]
  public async Task AnOldFolderThatAnotherAppUsesStays()
  {
    WriteManifest(from, OtherApp);

    Move();

    await AssertMoved();
    AssertGameIn(game);
    Assert.That(MoveFolders(from, ""), Is.Empty);
  }

  [Test]
  public async Task AGameFolderOnAnotherDriveThanItsManifestIsStoredToo()
  {
    // In memory: a drive of its own that needs no root
    var drive = Directory.CreateDirectory($"/dev/shm/steambus-move-{Guid.NewGuid()}").FullName;
    try
    {
      Directory.Delete(Path.Join(to, "common"));
      Directory.CreateSymbolicLink(Path.Join(to, "common"), drive);
      var flushed = new List<string>();
      OnFlush((folder) => { if (File.Exists(Path.Join(moved, "game.bin"))) flushed.Add(folder); });

      Move();

      await AssertMoved();
      Assert.That(flushed, Is.SupersetOf(new[] { Path.Join(to, "common"), to }));
      Assert.That(Path.Join(drive, "Game", "game.bin"), Does.Exist);
    }
    finally
    {
      Directory.Delete(drive, true);
      File.Delete(Path.Join(to, "common"));
    }
  }

  [TestCase(1)]
  [TestCase(2)]
  public void WhatACrashLeftSetAsideComesBackOnlyIfItIsClear(int folders)
  {
    for (var i = 0; i < folders; i++)
      Write(Path.Join(to, "common", $".steambus-move-replaced-{i}-Game", "notes.txt"), "not ours");
    // Its size can't be read
    File.CreateSymbolicLink(Path.Join(to, "common", ".steambus-move-replaced-0-Game", "broken"), "nowhere");
    Write(Path.Join(to, "common", ".steambus-move-replaced-5-Other-Game", "notes.txt"), "another game");

    Move(onProgress: (_) => Cancel());

    AssertGameIn(game);
    Assert.Multiple(() =>
    {
      Assert.That(File.Exists(Path.Join(moved, "notes.txt")), Is.EqualTo(folders == 1));
      Assert.That(MoveFolders(to, "replaced"), Has.Length.EqualTo(folders == 1 ? 1 : 3));
    });
  }

  [TestCase(1)]
  [TestCase(2)]
  [TestCase(3)]
  public void ADriveThatCannotStoreTheNewCopyKeepsTheOldOne(int failing)
  {
    WriteManifest(to, App);
    Write(Path.Join(moved, "notes.txt"), "not ours");
    var flushes = 0;
    OnFlush((_) => { if (++flushes == failing) throw new IOException("drive error"); });

    Move();

    AssertNotMoved(hasManifest: true);
    Assert.That(Directory.GetFileSystemEntries(moved), Is.EqualTo(new[] { Path.Join(moved, "notes.txt") }));
  }

  [Test]
  public async Task TheOldFilesStayUntilTheirDriveHasForgottenTheManifest()
  {
    OnFlush((folder) => { if (folder == from) throw new IOException("drive error"); });

    Move();

    await AssertMoved();
    Assert.That(MoveFolders(from, "old"), Has.Length.EqualTo(1));
    AssertGameIn(MoveFolders(from, "old")[0]);
  }

  [Test]
  public void AFullDriveKeepsTheOldCopy()
  {
    File.WriteAllBytes(Path.Join(game, "large.bin"), new byte[4 << 20]);

    // Like on a full drive, the file is cut off in the middle and the write fails
    using (new FileSizeLimit(1 << 20))
      Move();

    AssertNotMoved();
    Assert.That(moved, Does.Not.Exist);
  }

  [Test]
  public void AFullDriveHasAnErrorOfItsOwn()
  {
    // Every write to this device fails like one on a full drive
    OnFlush((_) => File.WriteAllText("/dev/full", "x"));

    Move();

    AssertNotMoved();
    Assert.That(failed, Is.EqualTo(new[] { DbusErrors.NotEnoughSpace }));
  }

  [Test]
  public async Task ASecondMoveOfTheSameGameIsRefused()
  {
    var started = false;

    Move(onProgress: (_) =>
    {
      if (started) return;
      started = true;
      Task.Run(() => Move(Path.Join(dir, "third", "steamapps", "common", "Game"))).Wait();
      Assert.That(failed, Is.EqualTo(new[] { DbusErrors.DownloadInProgress }));
      failed.Clear();
    });

    await AssertMoved();
    Assert.That(Path.Join(dir, "third"), Does.Not.Exist);
  }

  [Test]
  public async Task ALinkBackToTheGameIsNotFollowed()
  {
    Directory.CreateSymbolicLink(Path.Join(game, "saves", "loop"), game);

    Move();

    await AssertMoved();
    Assert.That(Path.Join(moved, "saves", "loop"), Does.Not.Exist);
  }

  [Test]
  public void AMoveToTheSameFolderKeepsTheGame()
  {
    Directory.CreateSymbolicLink(Path.Join(dir, "link"), Path.Join(dir, "first"));
    var sameFolder = Path.Join(dir, "link", "steamapps", "common", "Game");

    Move(sameFolder);

    AssertGameIn(game);
    Assert.Multiple(() =>
    {
      Assert.That(failed, Is.Empty);
      Assert.That(completed, Is.EqualTo(new[] { sameFolder }));
      Assert.That(Manifest(from), Does.Exist);
      Assert.That(MoveFolders(from, ""), Is.Empty);
    });
  }

  [Test]
  public async Task ADestinationThatLeadsBackToTheOldCopyIsReplaced()
  {
    Directory.CreateDirectory(moved);
    Directory.CreateSymbolicLink(Path.Join(moved, "saves"), Path.Join(game, "saves"));

    Move();

    await AssertMoved();
  }

  [Test]
  public async Task ALinkAtTheDestinationIsReplacedByTheFile()
  {
    Directory.CreateDirectory(moved);
    File.CreateSymbolicLink(Path.Join(moved, "game.bin"), Path.Join(game, "game.bin"));

    Move();

    await AssertMoved();
  }

  /// <summary>
  /// Makes writes past a size fail for this process
  /// </summary>
  sealed class FileSizeLimit : IDisposable
  {
    const int RLIMIT_FSIZE = 1;
    const int SIGXFSZ = 25;

    readonly PosixSignalRegistration ignored = PosixSignalRegistration.Create((PosixSignal)SIGXFSZ, (context) => context.Cancel = true);
    readonly Limit before;

    public FileSizeLimit(ulong bytes)
    {
      Assert.That(getrlimit(RLIMIT_FSIZE, out before), Is.Zero);
      var limit = before with { Current = bytes };
      Assert.That(setrlimit(RLIMIT_FSIZE, limit), Is.Zero);
    }

    public void Dispose()
    {
      Assert.That(setrlimit(RLIMIT_FSIZE, before), Is.Zero);
      ignored.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    record struct Limit(ulong Current, ulong Maximum);

    [DllImport("libc", SetLastError = true)]
    static extern int getrlimit(int resource, out Limit limit);

    [DllImport("libc", SetLastError = true)]
    static extern int setrlimit(int resource, in Limit limit);
  }
}
