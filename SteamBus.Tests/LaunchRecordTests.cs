using System.Security.Cryptography;
using System.Text;
using Playtron.Plugin;
using Steam.Cloud;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamBus.Tests;

// Like Steam's client, an upload deletes a cloud save only when the game removed it during the session:
// it was on this device and equal to the cloud's copy at launch, after a complete download, and is gone now.
public class LaunchRecordTests
{
  const uint Account = 1;
  const uint App = 881100;
  const string Root = "%WinAppDataLocalLow%Studio/";
  static readonly CloudPathObject[] Paths = [new() { alias = Root, path = "/saves", pattern = "*", recursive = true, platforms = ["all"] }];

  string dir = "";

  [SetUp]
  public void MakeDir() => dir = Directory.CreateTempSubdirectory("steambus-launch-").FullName;

  [TearDown]
  public void RemoveDir() => Directory.Delete(dir, true);

  static RemoteCacheFile Cloud(string name, string content = "", ECloudStoragePersistState state = ECloudStoragePersistState.k_ECloudStoragePersistStatePersisted) =>
    new(new CCloud_AppFileInfo
    {
      sha_file = SHA1.HashData(Encoding.UTF8.GetBytes(content == "" ? name : content)),
      raw_file_size = 1,
      time_stamp = 1792440057,
      persist_state = state,
    }, Root + name);

  static Dictionary<string, RemoteCacheFile> CloudOf(params RemoteCacheFile[] files) =>
    files.ToDictionary(file => file.GetRemotePath());

  // Files on this device whose content equals what Cloud(name) holds.
  Dictionary<string, LocalFile> LocalOf(params string[] names)
  {
    var files = new Dictionary<string, LocalFile>();
    foreach (var name in names)
    {
      var path = Path.Join(dir, name);
      File.WriteAllText(path, name);
      var file = new LocalFile(path, name, Root, ERemoteStoragePlatform.All);
      files[file.GetRemotePath()] = file;
    }
    return files;
  }

  static LaunchRecord RecordOf(params string[] names) =>
    new(names.ToDictionary(name => Root + name, name => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant()));

  [Test]
  public void TheRecordHoldsOnlySavesEqualToTheCloudsCopy()
  {
    var cache = CloudOf(Cloud("synced.sav"), Cloud("changed.sav", "older"), Cloud("deleted.sav", state: ECloudStoragePersistState.k_ECloudStoragePersistStateDeleted));
    var record = LaunchRecord.Take(LocalOf("synced.sav", "changed.sav", "deleted.sav", "new.sav"), cache);
    Assert.That(record.Synced.Keys, Is.EqualTo(new[] { Root + "synced.sav" }));
  }

  [Test]
  public void ASaveTheGameRemovedDuringTheSessionIsDeleted()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var (delete, refused) = LaunchRecord.Deletes(RecordOf("a.sav", "b.sav", "c.sav", "d.sav"), LocalOf("a.sav", "b.sav", "c.sav"), cache, false);
    Assert.That(refused, Is.Null);
    Assert.That(delete, Is.EqualTo(new[] { Root + "d.sav" }));
  }

  [Test]
  public void WithoutALaunchRecordNothingIsDeleted()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var (delete, refused) = LaunchRecord.Deletes(null, LocalOf("a.sav", "b.sav", "c.sav"), cache, false);
    Assert.That(delete, Is.Empty);
    Assert.That(refused, Is.Not.Null);
  }

  [Test]
  public void ASaveThatWasNotOnThisDeviceAtLaunchStaysInTheCloud()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var (delete, _) = LaunchRecord.Deletes(RecordOf("a.sav", "b.sav", "c.sav"), LocalOf("a.sav", "b.sav", "c.sav"), cache, false);
    Assert.That(delete, Is.Empty);
  }

  [Test]
  public void ASaveChangedInTheCloudSinceLaunchStaysInTheCloud()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav", "from another device"));
    var (delete, _) = LaunchRecord.Deletes(RecordOf("a.sav", "b.sav", "c.sav", "d.sav"), LocalOf("a.sav", "b.sav", "c.sav"), cache, false);
    Assert.That(delete, Is.Empty);
  }

  [Test]
  public void AnEmptyOrMissingSaveFolderDeletesNothing()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var (delete, refused) = LaunchRecord.Deletes(RecordOf("d.sav"), LocalOf(), cache, false);
    Assert.That(delete, Is.Empty);
    Assert.That(refused, Is.Not.Null);
  }

  [Test]
  public void DeletesAreRefusedWhenTheCloudMovedSinceTheLastSync()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var (delete, refused) = LaunchRecord.Deletes(RecordOf("a.sav", "b.sav", "c.sav", "d.sav"), LocalOf("a.sav", "b.sav", "c.sav"), cache, true);
    Assert.That(delete, Is.Empty);
    Assert.That(refused, Is.Not.Null);
  }

  [Test]
  public void ABatchDeletingHalfTheCloudDeletesNothingButStillUploads()
  {
    var cache = CloudOf(Cloud("a.sav"), Cloud("b.sav"), Cloud("c.sav"), Cloud("d.sav"));
    var local = LocalOf("a.sav", "b.sav", "progress.sav");
    var (delete, refused) = LaunchRecord.Deletes(RecordOf("a.sav", "b.sav", "c.sav", "d.sav"), local, cache, false);
    Assert.That(delete, Is.Empty);
    Assert.That(refused, Is.Not.Null);

    var analysis = new CloudUtils.AnalisisResult { changedLocal = [local[Root + "progress.sav"]], missingLocal = [cache[Root + "c.sav"], cache[Root + "d.sav"]] };
    var (upload, planned) = CloudUtils.PlanUpload(analysis, delete);
    Assert.That(upload, Is.EqualTo(new[] { Root + "progress.sav" }));
    Assert.That(planned, Is.Empty);
  }

  [Test]
  public void ALaunchAfterADownloadThatDidNotCompleteHasNoRecord()
  {
    var records = new LaunchRecords();
    records.DownloadCompleted(Account, App, Paths);
    records.Launched(Account, App, RecordOf("a.sav"));
    records.TakeForUpload(Account, App);

    records.DownloadStarted(App);
    Assert.That(records.DownloadedFor(Account, App), Is.Null);
  }

  [Test]
  public void ADownloadFromLongBeforeTheLaunchDoesNotCount()
  {
    var time = DateTime.UtcNow;
    var records = new LaunchRecords(() => time);
    records.DownloadCompleted(Account, App, Paths);
    Assert.That(records.DownloadedFor(Account, App), Is.EqualTo(Paths));
    time += LaunchRecords.DownloadValidFor + TimeSpan.FromSeconds(1);
    Assert.That(records.DownloadedFor(Account, App), Is.Null);
  }

  [Test]
  public void ALaunchWithoutARecordDropsTheOneBeforeIt()
  {
    var records = new LaunchRecords();
    records.Launched(Account, App, RecordOf("a.sav"));
    records.Launched(Account, App, null);
    Assert.That(records.TakeForUpload(Account, App), Is.Null);
  }

  [Test]
  public void OnlyTheFirstUploadAfterALaunchGetsItsRecord()
  {
    var records = new LaunchRecords();
    var record = RecordOf("a.sav");
    records.Launched(Account, App, record);
    Assert.That(records.TakeForUpload(Account, App), Is.SameAs(record));
    Assert.That(records.TakeForUpload(Account, App), Is.Null);
  }

  [Test]
  public void AnUploadQueuedAcrossAReinstallHasNoRecord()
  {
    var records = new LaunchRecords();
    records.Launched(Account, App, RecordOf("a.sav"));
    records.Forget(App);
    Assert.That(records.TakeForUpload(Account, App), Is.Null);
  }

  [Test]
  public void AnotherAccountsLaunchGivesNoRecord()
  {
    var records = new LaunchRecords();
    records.DownloadCompleted(Account, App, Paths);
    records.Launched(Account, App, RecordOf("a.sav"));
    Assert.That(records.TakeForUpload(Account + 1, App), Is.Null);
    records.DownloadCompleted(Account, App, Paths);
    Assert.That(records.DownloadedFor(Account + 1, App), Is.Null);
  }

  class FakeBatches : ICloudBatchApi
  {
    public List<string> Calls = [];

    public Task<CCloud_BeginAppUploadBatch_Response?> BeginAppUploadBatch(uint appid, string[] filesToUpload, string[] filesToDelete)
    {
      Calls.Add($"begin upload={filesToUpload.Length} delete={filesToDelete.Length}");
      return Task.FromResult<CCloud_BeginAppUploadBatch_Response?>(new() { batch_id = 7 });
    }

    public Task<CCloud_ClientDeleteFile_Response?> DeleteFileAsync(uint appid, string file, ulong batch_id)
    {
      Calls.Add($"delete {file}");
      return Task.FromResult<CCloud_ClientDeleteFile_Response?>(new());
    }

    public Task<CCloud_CompleteAppUploadBatch_Response?> CompleteAppUploadBatch(uint appid, ulong batch_id, uint batch_eresult)
    {
      Calls.Add($"complete {(EResult)batch_eresult}");
      return Task.FromResult<CCloud_CompleteAppUploadBatch_Response?>(new());
    }
  }

  // A rename uploads save01 and deletes save00: if save01 did not arrive, save00 must stay.
  [Test]
  public async Task NoSaveIsDeletedWhenAnUploadOfTheSessionFailed()
  {
    var api = new FakeBatches();
    var ok = await CloudUtils.DeleteAfterUploadsAsync(api, App, false, [Root + "save00"]);
    Assert.That(api.Calls, Is.Empty);
    Assert.That(ok, Is.True);
  }

  [Test]
  public async Task RemovedSavesAreDeletedInTheirOwnBatchOnceTheUploadsCommitted()
  {
    var api = new FakeBatches();
    var ok = await CloudUtils.DeleteAfterUploadsAsync(api, App, true, [Root + "save00"]);
    Assert.That(api.Calls, Is.EqualTo(new[] { "begin upload=0 delete=1", $"delete {Root}save00", "complete OK" }));
    Assert.That(ok, Is.True);
  }
}
