using System.Security.Cryptography;
using System.Text;
using Playtron.Plugin;
using Steam.Cloud;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamBus.Tests;

public class CloudCacheStateTests
{
  const uint App = 1863080;
  const string Prefix = "%WinAppDataLocalLow%Studio/Game/";
  const ulong CloudTime = 1783621685;

  string dir = "";
  string saves = "";
  string cachePath = "";

  [SetUp]
  public void MakeDir()
  {
    dir = Directory.CreateTempSubdirectory("steambus-remotecache-").FullName;
    saves = Path.Join(dir, "saves");
    Directory.CreateDirectory(saves);
    cachePath = Path.Join(dir, "userdata", "remotecache.vdf");
  }

  [TearDown]
  public void RemoveDir() => Directory.Delete(dir, true);

  static string Sha(string content) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

  void Local(string name, string content, ulong time)
  {
    var path = Path.Join(saves, name);
    File.WriteAllText(path, content);
    File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddSeconds(time));
  }

  IReadOnlyDictionary<string, LocalFile> ScanLocal() => Steam.Cloud.SteamCloud.MapFilePaths(
  [
    new CloudPathObject { alias = "%WinAppDataLocalLow%Studio/Game", path = saves, pattern = "*", recursive = true, platforms = [] },
  ]);

  static CCloud_GetAppFileChangelist_Response Cloud(ulong changeNumber, params (string Name, string Content)[] files)
  {
    var cloud = new CCloud_GetAppFileChangelist_Response { current_change_number = changeNumber };
    cloud.path_prefixes.Add(Prefix);
    foreach (var (name, content) in files)
    {
      var bytes = Encoding.UTF8.GetBytes(content);
      cloud.files.Add(new CCloud_AppFileInfo
      {
        file_name = name,
        sha_file = SHA1.HashData(bytes),
        raw_file_size = (uint)bytes.Length,
        time_stamp = CloudTime,
        persist_state = ECloudStoragePersistState.k_ECloudStoragePersistStatePersisted,
        platforms_to_sync = uint.MaxValue,
        path_prefix_index = 0,
      });
    }
    return cloud;
  }

  // A cache as an earlier sync left it: change number 5 and both saves at their old content.
  RemoteCache Earlier()
  {
    var cache = new RemoteCache(App, cachePath);
    CloudCacheState.Record(cache, Cloud(5, ("slot0.dat", "old 0"), ("slot1.dat", "old 1")),
      new Dictionary<string, LocalFile>(), ERemoteStoragePlatform.All, [], SyncState.Upload);
    cache.Save();
    return new RemoteCache(App, cachePath);
  }

  Task<bool> RecordAsync(RemoteCache cache, CCloud_GetAppFileChangelist_Response? cloud, SyncState direction, params string[] deleted) =>
    CloudCacheState.RecordAsync(cache, () => Task.FromResult(cloud), ScanLocal, ERemoteStoragePlatform.Windows, deleted, direction);

  Dictionary<string, RemoteCacheFile> Written() => new RemoteCache(App, cachePath).MapRemoteCacheFiles();

  [Test]
  public async Task ADownloadLeavesTheCacheEqualToTheCloud()
  {
    var cache = Earlier();
    Local("slot0.dat", "cloud 0", CloudTime);
    Local("slot1.dat", "cloud 1", CloudTime);

    Assert.That(await RecordAsync(cache, Cloud(29, ("slot0.dat", "cloud 0"), ("slot1.dat", "cloud 1")), SyncState.Download), Is.True);

    Assert.That(new RemoteCache(App, cachePath).GetChangeNumber(), Is.EqualTo(29));
    var files = Written();
    Assert.That(files.Keys, Is.EquivalentTo(new[] { Prefix + "slot0.dat", Prefix + "slot1.dat" }));
    var slot0 = files[Prefix + "slot0.dat"];
    Assert.That(slot0.Sha, Is.EqualTo(Sha("cloud 0")));
    Assert.That(slot0.Size, Is.EqualTo(7));
    Assert.That(slot0.RemoteTime, Is.EqualTo(CloudTime));
    Assert.That(slot0.LocalTime, Is.EqualTo(CloudTime));
    Assert.That(slot0.SyncState, Is.EqualTo(ERemoteStorageSyncState.unknown));
    Assert.That(files[Prefix + "slot1.dat"].Sha, Is.EqualTo(Sha("cloud 1")));
  }

  [Test]
  public async Task ADownloadThatMissedAFileKeepsItsOldEntryAndTheOldChangeNumber()
  {
    var cache = Earlier();
    Local("slot0.dat", "cloud 0", CloudTime);
    Local("slot1.dat", "old 1", CloudTime - 100);

    await RecordAsync(cache, Cloud(29, ("slot0.dat", "cloud 0"), ("slot1.dat", "cloud 1")), SyncState.Download);

    // Steam's client still sees the cloud as ahead and fetches slot1, instead of taking the old copy as a local change.
    Assert.That(new RemoteCache(App, cachePath).GetChangeNumber(), Is.EqualTo(5));
    Assert.That(Written()[Prefix + "slot0.dat"].Sha, Is.EqualTo(Sha("cloud 0")));
    Assert.That(Written()[Prefix + "slot1.dat"].Sha, Is.EqualTo(Sha("old 1")));
  }

  [Test]
  public async Task AnUploadRecordsTheNewChangeNumberAndHashes()
  {
    var cache = Earlier();
    Local("slot0.dat", "new 0", CloudTime + 50);
    Local("slot1.dat", "new 1", CloudTime + 60);

    await RecordAsync(cache, Cloud(30, ("slot0.dat", "new 0"), ("slot1.dat", "new 1")), SyncState.Upload);

    Assert.That(new RemoteCache(App, cachePath).GetChangeNumber(), Is.EqualTo(30));
    Assert.That(Written()[Prefix + "slot0.dat"].Sha, Is.EqualTo(Sha("new 0")));
    Assert.That(Written()[Prefix + "slot0.dat"].LocalTime, Is.EqualTo(CloudTime + 50));
    Assert.That(Written()[Prefix + "slot1.dat"].Sha, Is.EqualTo(Sha("new 1")));
  }

  [Test]
  public async Task AFileThatDidNotUploadKeepsTheCloudsOldShaAsItsBaseline()
  {
    var cache = Earlier();
    Local("slot0.dat", "new 0", CloudTime + 50);
    Local("slot1.dat", "new 1", CloudTime + 60);

    // Steam raised the change number for the batch, but slot1 never arrived.
    await RecordAsync(cache, Cloud(30, ("slot0.dat", "new 0"), ("slot1.dat", "old 1")), SyncState.Upload);

    Assert.That(new RemoteCache(App, cachePath).GetChangeNumber(), Is.EqualTo(30));
    var slot1 = Written()[Prefix + "slot1.dat"];
    Assert.That(slot1.Sha, Is.EqualTo(Sha("old 1")));
    Assert.That(slot1.Sha, Is.Not.EqualTo(Sha("new 1")));
    Assert.That(slot1.LocalTime, Is.Not.EqualTo(CloudTime + 60));
    Assert.That(Written()[Prefix + "slot0.dat"].Sha, Is.EqualTo(Sha("new 0")));
  }

  [Test]
  public async Task ANewFileThatDidNotUploadHasNoBaseline()
  {
    var cache = Earlier();
    Local("slot0.dat", "old 0", CloudTime);
    Local("slot1.dat", "old 1", CloudTime);
    Local("slot2.dat", "new 2", CloudTime + 60);

    await RecordAsync(cache, Cloud(30, ("slot0.dat", "old 0"), ("slot1.dat", "old 1")), SyncState.Upload);

    Assert.That(Written().ContainsKey(Prefix + "slot2.dat"), Is.False);
  }

  [Test]
  public async Task ADeletionThatWentThroughDropsItsEntry()
  {
    var cache = Earlier();
    Local("slot0.dat", "old 0", CloudTime);

    await RecordAsync(cache, Cloud(30, ("slot0.dat", "old 0")), SyncState.Upload, Prefix + "slot1.dat");

    Assert.That(Written().Keys, Is.EqualTo(new[] { Prefix + "slot0.dat" }));
  }

  [Test]
  public async Task EntriesSteamBusDidNotTouchAreKept()
  {
    var cache = new RemoteCache(App, cachePath);
    var other = new CCloud_GetAppFileChangelist_Response { current_change_number = 5 };
    other.path_prefixes.Add("%WinMyDocuments%Studio/");
    other.files.Add(new CCloud_AppFileInfo
    {
      file_name = "settings.ini",
      sha_file = SHA1.HashData("ini"u8.ToArray()),
      raw_file_size = 3,
      time_stamp = 1700000000,
      platforms_to_sync = (uint)ERemoteStoragePlatform.OSX,
      path_prefix_index = 0,
    });
    CloudCacheState.Record(cache, other, new Dictionary<string, LocalFile>(), ERemoteStoragePlatform.All, [], SyncState.Upload);
    cache.Save();
    var before = new RemoteCache(App, cachePath).MapRemoteCacheFiles()["%WinMyDocuments%Studio/settings.ini"].GetKeyValue();
    Local("slot0.dat", "new 0", CloudTime);

    await RecordAsync(new RemoteCache(App, cachePath), Cloud(30, ("slot0.dat", "new 0")), SyncState.Upload);

    var after = Written()["%WinMyDocuments%Studio/settings.ini"].GetKeyValue();
    Assert.That(after.Children.Select(c => (c.Name, c.Value)), Is.EqualTo(before.Children.Select(c => (c.Name, c.Value))));
  }

  [Test]
  public async Task WithoutTheCloudsFileListTheCacheStaysAsItWas()
  {
    var cache = Earlier();
    var bytes = File.ReadAllBytes(cachePath);
    Local("slot0.dat", "new 0", CloudTime + 50);

    Assert.That(await RecordAsync(cache, null, SyncState.Upload), Is.False);
    var delta = Cloud(30, ("slot0.dat", "new 0"));
    delta.is_only_delta = true;
    Assert.That(await RecordAsync(cache, delta, SyncState.Upload), Is.False);
    Assert.That(await CloudCacheState.RecordAsync(cache, () => throw new TimeoutException(), ScanLocal,
      ERemoteStoragePlatform.Windows, [], SyncState.Upload), Is.False);

    Assert.That(File.ReadAllBytes(cachePath), Is.EqualTo(bytes));
  }

  [Test]
  public async Task TheFileHasTheKeysSteamsClientWrites()
  {
    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
    File.WriteAllText(cachePath, $"\"{App}\"\n{{\n\t\"ChangeNumber\"\t\t\"11\"\n\t\"ostype\"\t\t\"-1\"\n}}\n");
    Local("slot0.dat", "new 0", CloudTime);

    await RecordAsync(new RemoteCache(App, cachePath), Cloud(12, ("slot0.dat", "new 0")), SyncState.Upload);

    var data = KeyValue.LoadFromString(File.ReadAllText(cachePath))!;
    Assert.That(data.Name, Is.EqualTo(App.ToString()));
    Assert.That(data.Children.Where(c => c.Children.Count == 0).Select(c => (c.Name, c.Value)),
      Is.EqualTo(new[] { ("ChangeNumber", "12"), ("OSType", "-203") }));
    var file = data.Children.Single(c => c.Children.Count > 0);
    Assert.That(file.Name, Is.EqualTo("Studio/Game/slot0.dat"));
    Assert.That(file.Children.Select(c => c.Name), Is.EqualTo(new[]
      { "root", "size", "localtime", "time", "remotetime", "sha", "syncstate", "persiststate", "platformstosync2" }));
    Assert.That(file["root"].Value, Is.EqualTo("12"));
    Assert.That(file["sha"].Value, Is.EqualTo(Sha("new 0")));
    Assert.That(file["syncstate"].Value, Is.EqualTo("1"));
    Assert.That(file["persiststate"].Value, Is.EqualTo("0"));
    Assert.That(file["platformstosync2"].Value, Is.EqualTo("-1"));
  }

  [Test]
  public async Task TheClientsOwnOsTypeIsKept()
  {
    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
    File.WriteAllText(cachePath, $"\"{App}\"\n{{\n\t\"ChangeNumber\"\t\t\"11\"\n\t\"OSType\"\t\t\"16\"\n}}\n");
    Local("slot0.dat", "new 0", CloudTime);

    await RecordAsync(new RemoteCache(App, cachePath), Cloud(12, ("slot0.dat", "new 0")), SyncState.Upload);

    Assert.That(KeyValue.LoadFromString(File.ReadAllText(cachePath))!["OSType"].Value, Is.EqualTo("16"));
  }
}
