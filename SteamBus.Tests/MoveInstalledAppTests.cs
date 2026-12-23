namespace SteamBus.Tests;

/// <summary>
/// Moves a game between two libraries in a temporary folder: whatever goes wrong, one whole copy stays.
/// </summary>
public class MoveInstalledAppTests
{
  const uint App = 2321470;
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
    File.WriteAllText(Manifest(from), $$"""
      "AppState"
      {
        "appid" "{{App}}"
        "StateFlags" "4"
        "installdir" "Game"
      }
      """);

    store = await DepotConfigStore.CreateAsync([from]);
    completed.Clear();
    failed.Clear();
  }

  [TearDown]
  public void RemoveDir()
  {
    foreach (var folder in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
      if (new DirectoryInfo(folder).LinkTarget == null)
        File.SetUnixFileMode(folder, ReadOnlyFolder | UnixFileMode.UserWrite);
    Directory.Delete(dir, true);
  }

  static string Manifest(string library) => Path.Join(library, $"appmanifest_{App}.acf");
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
      Assert.That(Directory.GetFiles(moved, ".steambus*"), Is.Empty);
    });
  }

  void AssertNotMoved()
  {
    AssertGameIn(game);
    Assert.Multiple(() =>
    {
      Assert.That(completed, Is.Empty);
      Assert.That(failed, Has.Count.EqualTo(1));
      Assert.That(store.GetInstallDirectory(App), Is.EqualTo(game));
      Assert.That(Manifest(from), Does.Exist);
      Assert.That(ExtraManifest(from), Does.Exist);
      Assert.That(Directory.GetFiles(to), Is.Empty);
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
    });
  }

  [Test]
  public async Task AnOldFolderThatCannotBeRemovedLeavesTheNewCopyAlone()
  {
    File.SetUnixFileMode(Path.Join(game, "saves"), ReadOnlyFolder);

    Move();

    await AssertMoved();
  }

  [TestCase("the new", 0)]
  [TestCase("an older  save", -1)]
  [TestCase("the oldest save", -1)]
  public async Task AnotherFileAtTheDestinationIsReplaced(string content, int days)
  {
    Write(Path.Join(moved, "saves", "slot1.dat"), content, Written.AddDays(days));

    Move();

    await AssertMoved();
  }

  [Test]
  public void AFailedMoveRemovesOnlyWhatItCreated()
  {
    var notOurs = Path.Join(moved, "saves", "notes.txt");
    Write(notOurs, "not ours");
    File.SetUnixFileMode(Path.Join(game, "game.bin"), UnixFileMode.None);

    Move();

    File.SetUnixFileMode(Path.Join(game, "game.bin"), UnixFileMode.UserRead);
    AssertNotMoved();
    Assert.That(Directory.GetFiles(moved, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { notOurs }));
  }

  [Test]
  public void ACancelledMoveRemovesOnlyWhatItCreated()
  {
    var notOurs = Path.Join(moved, "notes.txt");
    Write(notOurs, "not ours");

    Move(onProgress: (_) => Cancel());

    AssertNotMoved();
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
      Assert.That(Directory.GetFiles(game, ".steambus*"), Is.Empty);
    });
  }

  [Test]
  public void ADestinationThatLeadsBackToTheOldCopyIsRefused()
  {
    Directory.CreateDirectory(moved);
    Directory.CreateSymbolicLink(Path.Join(moved, "saves"), Path.Join(game, "saves"));

    Move();

    AssertNotMoved();
  }

  [Test]
  public async Task ALinkAtTheDestinationIsReplacedByTheFile()
  {
    Directory.CreateDirectory(moved);
    File.CreateSymbolicLink(Path.Join(moved, "game.bin"), Path.Join(game, "game.bin"));

    Move();

    await AssertMoved();
  }
}
