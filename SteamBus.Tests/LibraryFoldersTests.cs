using Steam.Config;

namespace SteamBus.Tests;

/// <summary>
/// Names a drive, a temporary folder here: its library is only made for an app that goes there.
/// </summary>
public class LibraryFoldersTests
{
  const uint App = 2321470;

  string dir = "";
  string drive = "";

  [SetUp]
  public void PlugInDrive()
  {
    dir = Directory.CreateTempSubdirectory("steambus-drive-").FullName;
    drive = Directory.CreateDirectory(Path.Join(dir, "Games")).FullName;
  }

  [TearDown]
  public void RemoveDrive()
  {
    Directory.Delete(dir, true);
    File.Delete(LibraryFoldersConfig.DefaultPath());
  }

  static string Library(string drive) => Path.Join(drive, "SteamLibrary");
  static string Common(string drive) => Path.Join(Library(drive), "steamapps", "common");
  static string LibraryFile(string drive) => Path.Join(Library(drive), LibraryFoldersConfig.EXTERNAL_FILENAME);
  static string[] FilesOn(string drive) => Directory.GetFileSystemEntries(drive, "*", SearchOption.AllDirectories);

  static async Task<List<string>> Listed() => (await LibraryFoldersConfig.CreateAsync()).GetInstallDirectories();

  [Test]
  public async Task NothingIsWrittenToADriveThatWasNotPicked()
  {
    LibraryFoldersConfig.AddDrive(drive);
    var store = await DepotConfigStore.CreateAsync();
    await store.Reload();

    var listed = await Listed();
    Assert.Multiple(() =>
    {
      Assert.That(FilesOn(drive), Is.Empty);
      Assert.That(listed, Is.EqualTo(new[] { Path.Join(SteamConfig.GetConfigDirectory(), "steamapps", "common") }));
    });
  }

  [Test]
  public async Task AnEmptyLibraryLeftOnADriveStaysAsItIs()
  {
    Directory.CreateDirectory(Library(drive));
    File.WriteAllText(LibraryFile(drive), "left by an earlier version");

    LibraryFoldersConfig.AddDrive(drive);

    Assert.That(await Listed(), Does.Not.Contain(Common(drive)));
    Assert.That(FilesOn(drive), Is.EquivalentTo(new[] { Library(drive), LibraryFile(drive) }));
    Assert.That(File.ReadAllText(LibraryFile(drive)), Is.EqualTo("left by an earlier version"));
  }

  [Test]
  public async Task AppsInALibraryAreKnownWhenItsDriveIsNamed()
  {
    var store = await DepotConfigStore.CreateAsync();
    Directory.CreateDirectory(Path.Join(Common(drive), "Game"));
    File.WriteAllText(Path.Join(Library(drive), "steamapps", $"appmanifest_{App}.acf"), $$"""
      "AppState"
      {
        "appid" "{{App}}"
        "StateFlags" "4"
        "installdir" "Game"
      }
      """);

    LibraryFoldersConfig.AddDrive(drive);
    await store.Reload();

    Assert.That(store.GetInstallDirectory(App), Is.EqualTo(Path.Join(Common(drive), "Game")));
  }

  [Test]
  public async Task PickingADriveMakesItsLibrary()
  {
    LibraryFoldersConfig.AddDrive(drive);

    // The second time the drive was emptied, and is still listed
    for (var time = 0; time < 2; time++)
    {
      var installRoot = await Disk.GetInstallRoot(drive, "Game");
      Assert.That(installRoot, Is.EqualTo(Path.Join(Common(drive), "Game")));
      Assert.That(Common(drive), Does.Exist);
      Assert.That(LibraryFile(drive), Does.Exist);
      Assert.That((await Listed()).Count((folder) => folder == Common(drive)), Is.EqualTo(1));

      Directory.Delete(Library(drive), true);
    }
  }

  [Test]
  public async Task AnAppGoesToThePickedDriveAndNotToOneWithALongerName()
  {
    var other = Directory.CreateDirectory(Path.Join(dir, "Games1")).FullName;
    await Disk.GetInstallRoot(other, "Game");
    var before = FilesOn(other);

    Assert.That(await Disk.GetInstallRoot(drive, "Other"), Is.EqualTo(Path.Join(Common(drive), "Other")));
    Assert.That(FilesOn(other), Is.EquivalentTo(before));
  }

  [Test]
  public async Task ALibraryTheSteamClientLeftOutIsListedAgain()
  {
    var beforePick = await LibraryFoldersConfig.CreateAsync();
    LibraryFoldersConfig.AddDrive(drive);
    await Disk.GetInstallRoot(drive, "Game");

    // A client that started before the pick saves the list it knows
    beforePick.Save();

    Assert.That(await Listed(), Does.Contain(Common(drive)));
  }
}
