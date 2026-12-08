using Steam.Cloud;
using Steam.Config;
using SteamKit2.Internal;

namespace SteamBus.Tests;

// A save missing on this device is not a save the game deleted: a fresh install, or a download
// that failed or has not run yet, leaves the folder empty while Steam Cloud holds every file.
public class CloudDeleteGuardTests
{
  string dir = "";

  [SetUp]
  public void MakeDir() => dir = Directory.CreateTempSubdirectory("steambus-delete-").FullName;

  [TearDown]
  public void RemoveDir() => Directory.Delete(dir, true);

  static RemoteCacheFile Cached(string path) =>
    new(new CCloud_AppFileInfo { sha_file = new byte[20], raw_file_size = 26, time_stamp = 1792440057 }, path);

  LocalFile Local(string name)
  {
    var path = Path.Join(dir, name);
    File.WriteAllText(path, "changed");
    return new LocalFile(path, name, "%WinAppDataLocalLow%Studio/", SteamKit2.ERemoteStoragePlatform.All);
  }

  [Test]
  public void AnEmptySaveFolderRemovesNothingFromTheCloud()
  {
    var analysis = new CloudUtils.AnalisisResult
    {
      changedLocal = [],
      missingLocal = Enumerable.Range(0, 137).Select(i => Cached($"%WinAppDataLocalLow%Studio/flag_{i}")).ToList(),
    };
    var (upload, delete) = CloudUtils.PlanUpload(analysis);
    Assert.That(upload, Is.Empty);
    Assert.That(delete, Is.Empty);
  }

  [Test]
  public void ChangedSavesUploadWhileMissingOnesStayInTheCloud()
  {
    var analysis = new CloudUtils.AnalisisResult
    {
      changedLocal = [Local("progress.sav")],
      missingLocal = [Cached("%WinAppDataLocalLow%Studio/world.bin")],
    };
    var (upload, delete) = CloudUtils.PlanUpload(analysis);
    Assert.That(upload, Is.EqualTo(new[] { "%WinAppDataLocalLow%Studio/progress.sav" }));
    Assert.That(delete, Is.Empty);
  }
}
