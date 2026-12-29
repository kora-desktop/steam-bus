using System.Security.Cryptography;
using System.Text;
using Steam.Cloud;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamBus.Tests;

// Another device played since this one last synced, so the cloud has a newer save.
public class CloudConflictTests
{
  const string Root = "%WinAppDataLocalLow%Studio/";
  string save = "";

  [SetUp]
  public void SetUp()
  {
    save = Path.GetTempFileName();
    File.WriteAllText(save, "synced");
  }

  [TearDown]
  public void TearDown() => File.Delete(save);

  LocalFile Local() => new(save, "world.bin", Root, ERemoteStoragePlatform.All);

  static CloudUtils.AnalisisResult Analyze(LocalFile local, RemoteCacheFile? synced)
  {
    var changelist = new CCloud_GetAppFileChangelist_Response();
    changelist.files.Add(new CCloud_AppFileInfo
    {
      file_name = local.GetRemotePath(),
      sha_file = SHA1.HashData(Encoding.UTF8.GetBytes("played elsewhere")),
      platforms_to_sync = unchecked((uint)ERemoteStoragePlatform.All),
    });
    var cache = new Dictionary<string, RemoteCacheFile>();
    if (synced != null) cache[local.GetRemotePath()] = synced;
    return CloudUtils.AnalyzeSaves(changelist, cache, new() { [local.GetRemotePath()] = local }, ERemoteStoragePlatform.All);
  }

  // It was reported as a conflict on every start after another device had played.
  [Test]
  public void ASaveThatOnlyTheCloudChangedIsNoConflict()
  {
    var analysis = Analyze(Local(), new RemoteCacheFile(Local()));
    Assert.That(analysis.changedSinceSync, Is.False);
    Assert.That(analysis.changedLocal, Has.Count.EqualTo(1), "an upload that is forced still sends it");
  }

  [TestCase(60)]
  [TestCase(-60)]
  public void ASaveThatBothChangedIsAConflict(int secondsAfterSync)
  {
    var synced = new RemoteCacheFile(Local());
    var syncedAt = File.GetLastWriteTimeUtc(save);
    File.WriteAllText(save, "played here");
    File.SetLastWriteTimeUtc(save, syncedAt.AddSeconds(secondsAfterSync));
    Assert.That(Analyze(Local(), synced).changedSinceSync, Is.True);
  }

  [Test]
  public void ASaveThatWasNeverSyncedIsAConflict() =>
    Assert.That(Analyze(Local(), null).changedSinceSync, Is.True);
}
