using System.Net;
using Steam.Cloud;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamBus.Tests;

public class CloudDeleteTests
{
  const uint App = 2321470;

  class FakeApi : ICloudFileApi
  {
    public Task<CCloud_ClientFileDownload_Response> DownloadFileAsync(uint appid, string filename) =>
      Task.FromResult(new CCloud_ClientFileDownload_Response { url_host = "cloud.invalid", url_path = "/save", use_https = true });

    public Task<CCloud_ClientBeginFileUpload_Response> ClientBeginFileUpload(uint appid, string filename, byte[] sha, uint file_size, uint raw_file_size, ulong time_stamp, ERemoteStoragePlatform platformsToSync, ulong upload_batch_id) =>
      throw new NotImplementedException();

    public Task<CCloud_ClientCommitFileUpload_Response?> CientCommitFileUpload(uint appid, bool transfer_succeeded, string filename, byte[] file_sha) =>
      throw new NotImplementedException();
  }

  class Refuses : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
  }

  string dir = "";

  [SetUp]
  public void MakeDir() => dir = Directory.CreateTempSubdirectory("steambus-delete-").FullName;

  [TearDown]
  public void RemoveDir() => Directory.Delete(dir, true);

  static RemoteCacheFile CloudFile(ECloudStoragePersistState state) =>
    new(new CCloud_AppFileInfo { sha_file = [1], raw_file_size = 1, time_stamp = 1783621685 }, "%WinAppDataLocalLow%Studio/Game/slot1.dat") { PersistState = state };

  [Test]
  public async Task ADeletedCloudFileGivesItsSlotBackOnce()
  {
    var local = Path.Join(dir, "slot1.dat");
    File.WriteAllText(local, "progress");
    var semaphore = new SemaphoreSlim(2);

    var (_, error) = await CloudUtils.DownloadFileAsync(App, CloudFile(ECloudStoragePersistState.k_ECloudStoragePersistStateDeleted), local, semaphore, new HttpClient(new Refuses()), new FakeApi());

    Assert.That(error, Is.Null);
    Assert.That(File.Exists(local), Is.False);
    Assert.That(semaphore.CurrentCount, Is.EqualTo(2));
  }

  [Test]
  public async Task AFailedDownloadGivesItsSlotBackOnce()
  {
    var semaphore = new SemaphoreSlim(2);

    var (_, error) = await CloudUtils.DownloadFileAsync(App, CloudFile(ECloudStoragePersistState.k_ECloudStoragePersistStatePersisted), Path.Join(dir, "slot1.dat"), semaphore, new HttpClient(new Refuses()), new FakeApi());

    Assert.That(error, Is.Not.Null);
    Assert.That(semaphore.CurrentCount, Is.EqualTo(2));
  }
}
