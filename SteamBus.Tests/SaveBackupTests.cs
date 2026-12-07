using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Playtron.Plugin;
using Steam.Cloud;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamBus.Tests;

public class SaveBackupTests
{
  const uint Account = 1234;
  const uint App = 2321470;
  const string Alias = "%WinAppDataLocalLow%Studio/Game";
  const string CloudName = Alias + "/slot1.dat";

  class FakeDownloadApi(byte[] content) : ICloudFileApi
  {
    public Task<CCloud_ClientFileDownload_Response> DownloadFileAsync(uint appid, string filename) =>
      Task.FromResult(new CCloud_ClientFileDownload_Response
      {
        url_host = "cloud.invalid",
        url_path = "/save",
        use_https = true,
        file_size = (uint)content.Length,
        raw_file_size = (uint)content.Length,
      });

    public Task<CCloud_ClientBeginFileUpload_Response> ClientBeginFileUpload(uint appid, string filename, byte[] sha, uint file_size, uint raw_file_size, ulong time_stamp, ERemoteStoragePlatform platformsToSync, ulong upload_batch_id) =>
      throw new NotImplementedException();

    public Task<CCloud_ClientCommitFileUpload_Response?> CientCommitFileUpload(uint appid, bool transfer_succeeded, string filename, byte[] file_sha) =>
      throw new NotImplementedException();
  }

  class Storage(byte[] content) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
  }

  string dir = "";
  string saves = "";
  string backups = "";
  DateTime clock;

  [SetUp]
  public void MakeDir()
  {
    dir = Directory.CreateTempSubdirectory("steambus-backup-").FullName;
    saves = Path.Join(dir, "pfx", "AppData", "LocalLow", "Studio", "Game");
    backups = Path.Join(dir, "backups");
    Directory.CreateDirectory(saves);
    clock = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
  }

  [TearDown]
  public void RemoveDir() => Directory.Delete(dir, true);

  SaveBackup Backups(int keep = SaveBackup.DEFAULT_KEEP, long maxBytes = SaveBackup.DEFAULT_MAX_BYTES_PER_GAME) =>
    new(backups, keep, maxBytes, () => clock = clock.AddSeconds(1));

  CloudPathObject[] Paths() =>
  [
    new() { alias = "", path = Path.Join(dir, "remote"), pattern = "*", recursive = true, platforms = [] },
    new() { alias = Alias, path = saves, pattern = "*.dat", recursive = false, platforms = [] },
  ];

  SaveFile Save(string content)
  {
    var path = Path.Join(saves, "slot1.dat");
    File.WriteAllText(path, content);
    return new SaveFile(CloudName, path);
  }

  static RemoteCacheFile CloudFile(byte[] content) =>
    new(new CCloud_AppFileInfo { sha_file = SHA1.HashData(content), raw_file_size = (uint)content.Length, time_stamp = 1783621685 }, CloudName);

  static string BackedUp(string backup) => File.ReadAllText(Path.Join(backup, "WinAppDataLocalLow", "Studio", "Game", "slot1.dat"));

  [Test]
  public async Task ADownloadThatOverwritesASaveKeepsTheOldContentInABackup()
  {
    var local = Save("four months of progress").LocalPath;
    var cloud = Encoding.UTF8.GetBytes("july copy");
    var backup = Backups();

    var targets = CloudUtils.PrepareDownload(Account, App, [CloudFile(cloud)], Paths(), backup);
    Assert.That(targets.Single().Path, Is.EqualTo(local));
    var (_, error) = await CloudUtils.DownloadFileAsync(App, targets[0].File, targets[0].Path, new SemaphoreSlim(1), new HttpClient(new Storage(cloud)), new FakeDownloadApi(cloud));

    Assert.That(error, Is.Null);
    Assert.That(File.ReadAllText(local), Is.EqualTo("july copy"));
    var kept = backup.List(Account, App).Single();
    Assert.That(BackedUp(kept), Is.EqualTo("four months of progress"));
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Join(kept, SaveBackup.MANIFEST_NAME)));
    Assert.That(manifest.RootElement.GetProperty("reason").GetString(), Is.EqualTo("download"));
    Assert.That(manifest.RootElement.GetProperty("files")[0].GetProperty("original").GetString(), Is.EqualTo(local));
  }

  [Test]
  public async Task ADownloadThatDeletesASaveKeepsItInABackup()
  {
    var local = Save("progress").LocalPath;
    var file = CloudFile([]);
    file.PersistState = ECloudStoragePersistState.k_ECloudStoragePersistStateDeleted;
    var backup = Backups();

    var targets = CloudUtils.PrepareDownload(Account, App, [file], Paths(), backup);
    await CloudUtils.DownloadFileAsync(App, file, targets[0].Path, new SemaphoreSlim(1), new HttpClient(new Storage([])), new FakeDownloadApi([]));

    Assert.That(File.Exists(local), Is.False);
    Assert.That(BackedUp(backup.List(Account, App).Single()), Is.EqualTo("progress"));
  }

  [Test]
  public void ADownloadOfOnlyNewFilesMakesNoBackup()
  {
    var backup = Backups();
    CloudUtils.PrepareDownload(Account, App, [CloudFile([1])], Paths(), backup);
    Assert.That(Directory.Exists(backup.GameDirectory(Account, App)), Is.False);
  }

  [Test]
  public void ABackupEqualToTheNewestIsSkipped()
  {
    var backup = Backups();
    Assert.That(backup.Backup(Account, App, "client-start", [Save("slot")]), Is.EqualTo(SaveBackupResult.Saved));
    Assert.That(backup.Backup(Account, App, "download", [Save("slot")]), Is.EqualTo(SaveBackupResult.SameAsNewest));
    Assert.That(backup.List(Account, App), Has.Count.EqualTo(1));

    Assert.That(backup.Backup(Account, App, "download", [Save("slot, later")]), Is.EqualTo(SaveBackupResult.Saved));
    Assert.That(backup.List(Account, App), Has.Count.EqualTo(2));
  }

  [Test]
  public void OnlyTheNewestBackupsAreKept()
  {
    var backup = Backups(keep: 3);
    for (var i = 1; i <= 5; i++) backup.Backup(Account, App, "client-start", [Save($"save {i}")]);

    Assert.That(backup.List(Account, App).Select(BackedUp), Is.EqualTo(new[] { "save 3", "save 4", "save 5" }));
  }

  [Test]
  public void SavesOverTheSizeCapAreNotBackedUp()
  {
    var backup = Backups(maxBytes: 10);
    Assert.That(backup.Backup(Account, App, "download", [Save("more than ten bytes")]), Is.EqualTo(SaveBackupResult.TooLarge));
    Assert.That(Directory.Exists(backup.GameDirectory(Account, App)), Is.False);
  }

  [Test]
  public void OldBackupsGoWhenTheGameIsOverItsSizeCap()
  {
    var backup = Backups(maxBytes: 100);
    for (var i = 1; i <= 3; i++) backup.Backup(Account, App, "client-start", [Save(new string((char)('a' + i), 40))]);

    Assert.That(backup.List(Account, App).Select(BackedUp), Is.EqualTo(new[] { new string('c', 40), new string('d', 40) }));
  }

  [Test]
  public void TheTwoNewestBackupsStayWhateverTheSizeCapSays()
  {
    var backup = Backups(maxBytes: 100);
    for (var i = 1; i <= 3; i++) backup.Backup(Account, App, "client-start", [Save(new string((char)('a' + i), 60))]);

    Assert.That(backup.List(Account, App).Select(BackedUp), Is.EqualTo(new[] { new string('c', 60), new string('d', 60) }));
  }

  [Test]
  public async Task AFailedBackupDoesNotStopTheDownload()
  {
    var local = Save("progress").LocalPath;
    // A file where the backup folder should be makes every backup fail
    File.WriteAllText(backups, "");
    var cloud = Encoding.UTF8.GetBytes("cloud copy");

    var backup = Backups();
    Assert.That(backup.Backup(Account, App, "download", [Save("progress")]), Is.EqualTo(SaveBackupResult.Failed));

    var targets = CloudUtils.PrepareDownload(Account, App, [CloudFile(cloud)], Paths(), backup);
    var (_, error) = await CloudUtils.DownloadFileAsync(App, targets[0].File, targets[0].Path, new SemaphoreSlim(1), new HttpClient(new Storage(cloud)), new FakeDownloadApi(cloud));

    Assert.That(error, Is.Null);
    Assert.That(File.ReadAllText(local), Is.EqualTo("cloud copy"));
  }

  [Test]
  public void BackupNamesStayInsideTheBackup()
  {
    Assert.That(SaveBackup.BackupName("%WinAppDataLocalLow%Studio/../../slot.dat"), Is.EqualTo(Path.Join("WinAppDataLocalLow", "Studio", "_", "_", "slot.dat")));
    Assert.That(SaveBackup.BackupName("saves/slot.dat"), Is.EqualTo(Path.Join("remote", "saves", "slot.dat")));
  }

  [Test]
  public void WindowsSaveLocationsMapIntoTheGamesProtonPrefix()
  {
    CloudPathObject[] paths =
    [
      new() { alias = "", path = "/steam/userdata/1/2/remote", pattern = "*", platforms = [] },
      new() { alias = Alias, path = "C:/Users/{USER}/AppData/LocalLow/Studio/Game", pattern = "*.dat", platforms = [] },
    ];

    var mapped = SavePaths.InProtonPrefix(paths, App, "/games/steamapps/common/Game");

    Assert.That(mapped[0].path, Is.EqualTo("/steam/userdata/1/2/remote"));
    Assert.That(mapped[1].path, Is.EqualTo($"/games/steamapps/compatdata/{App}/pfx/drive_c/users/steamuser/AppData/LocalLow/Studio/Game"));
    Assert.That(mapped[1].alias, Is.EqualTo(Alias));
  }
}
