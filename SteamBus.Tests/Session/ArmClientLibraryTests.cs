using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SteamBus.Tests.Session;

public class ArmClientLibraryTests
{
  const string ManifestName = "steam_client_linuxarm64";
  const string PackageName = "bins_sdk_linuxarm64_linuxarm64.zip.b01057bb";
  static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
  static readonly TimeSpan StallLimit = TimeSpan.FromMilliseconds(500);

  string home = "";
  string root = "";
  string links = "";

  string Folder => Path.Join(root, "linuxarm64");
  string LinkPath => Path.Join(links, "sdkarm64");
  string Linked => File.ReadAllText(Path.Join(LinkPath, "steamclient.so"));
  string InstalledVersion => File.ReadAllText(Path.Join(Folder, "client-version"));

  [SetUp]
  public void SetUp()
  {
    home = Directory.CreateTempSubdirectory("steambus-arm-").FullName;
    root = Path.Join(home, "Steam");
    links = Path.Join(home, ".steam");
    Directory.CreateDirectory(Path.Join(root, "package"));
    Directory.CreateDirectory(links);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(home, true);

  void InstallClient(ulong version) =>
    File.WriteAllText(Path.Join(root, "package", "steam_client_steamrt64.manifest"), $"\"steamrt64\"\n{{\n\t\"version\"\t\t\"{version}\"\n}}\n");

  void InstallLibrary(ulong version, string folder = "linuxarm64")
  {
    Directory.CreateDirectory(Path.Join(root, folder));
    File.WriteAllText(Path.Join(root, folder, "steamclient.so"), $"library {version}");
    File.WriteAllText(Path.Join(root, folder, "client-version"), version.ToString());
  }

  static void Serve(FakeManifestServer cdn, ulong version, string manifestName = ManifestName, string? checksum = null)
  {
    using var archive = new MemoryStream();
    using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
    using (var writer = new StreamWriter(zip.CreateEntry("linuxarm64/steamclient.so").Open()))
      writer.Write($"library {version}");

    cdn.Packages[PackageName] = archive.ToArray();
    checksum ??= Convert.ToHexString(SHA256.HashData(archive.ToArray())).ToLower();
    cdn.Manifests[manifestName] = $"\"linuxarm64\"\n{{\n\t\"version\"\t\t\"{version}\"\n\t\"bins_sdk_linuxarm64_linuxarm64\"\n\t{{\n\t\t\"file\"\t\t\"{PackageName}\"\n\t\t\"sha2\"\t\t\"{checksum}\"\n\t}}\n}}\n";
  }

  Task Update(params FakeManifestServer[] hosts) =>
    ArmClientLibrary.Update(root, links, hosts.Select(host => host.Address).ToArray(), Limit, StallLimit);

  [Test]
  public async Task AMissingLibraryIsInstalledAndLinked()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 5);
    InstallClient(5);

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 5"));
    Assert.That(InstalledVersion, Is.EqualTo("5"));
    Assert.That(new FileInfo(LinkPath).LinkTarget, Is.EqualTo(Folder));
  }

  [Test]
  public async Task ACurrentLibraryAsksNoHost()
  {
    using var cdn = new FakeManifestServer();
    InstallClient(5);
    InstallLibrary(5);

    await Update(cdn);

    Assert.That(cdn.Requests, Is.Empty);
    Assert.That(Linked, Is.EqualTo("library 5"));
  }

  [Test]
  public async Task AnUpdatedClientReplacesTheLibrary()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 6);
    InstallClient(6);
    InstallLibrary(5);

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 6"));
    Assert.That(Directory.GetDirectories(root).Select(Path.GetFileName), Is.EquivalentTo(new[] { "package", "linuxarm64" }));
  }

  [Test]
  public async Task ABetaClientGetsTheLibraryOfItsBranch()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 7, "steam_client_publicbeta_linuxarm64");
    File.WriteAllText(Path.Join(root, "package", "beta"), "publicbeta\n");

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 7"));
  }

  [Test]
  public async Task AWrongChecksumKeepsTheEarlierLibrary()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 6, checksum: new string('0', 64));
    InstallClient(6);
    InstallLibrary(5);

    await Update(cdn);

    Assert.That(cdn.Requests, Does.Contain($"/{PackageName}"));
    Assert.That(Linked, Is.EqualTo("library 5"));
    Assert.That(InstalledVersion, Is.EqualTo("5"));
  }

  [Test]
  public async Task AClientYetToUpdateKeepsItsLibrary()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 7);
    InstallClient(6);
    InstallLibrary(5);

    await Update(cdn);

    Assert.That(cdn.Requests, Is.EqualTo(new[] { $"/{ManifestName}" }));
    Assert.That(Linked, Is.EqualTo("library 5"));
  }

  [Test]
  public async Task AStalledHostLeavesTimeForTheNext()
  {
    using var stalled = new FakeManifestServer { Hangs = true };
    using var cdn = new FakeManifestServer();
    Serve(cdn, 6);
    InstallClient(6);
    InstallLibrary(5);

    var clock = Stopwatch.StartNew();
    await Update(stalled, cdn);

    Assert.That(Linked, Is.EqualTo("library 6"));
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
  }

  [Test]
  public async Task ADownloadThatStallsLeavesTimeForTheNextHost()
  {
    using var stalled = new FakeManifestServer { PackageRest = new TaskCompletionSource().Task };
    using var cdn = new FakeManifestServer();
    Serve(stalled, 6);
    Serve(cdn, 6);
    InstallClient(6);
    InstallLibrary(5);

    var clock = Stopwatch.StartNew();
    await Update(stalled, cdn);

    Assert.That(stalled.Requests, Does.Contain($"/{PackageName}"));
    Assert.That(Linked, Is.EqualTo("library 6"));
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
  }

  [Test]
  public async Task ADownloadCarriesOnAfterALaunchStopsWaiting()
  {
    var rest = new TaskCompletionSource();
    using var cdn = new FakeManifestServer { PackageRest = rest.Task };
    Serve(cdn, 6);
    InstallClient(6);
    InstallLibrary(5);

    await ArmClientLibrary.Update(root, links, [cdn.Address], TimeSpan.FromMilliseconds(300), Limit);
    Assert.That(Linked, Is.EqualTo("library 5"));

    rest.SetResult();
    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 6"));
    Assert.That(cdn.Requests, Is.EqualTo(new[] { $"/{ManifestName}", $"/{PackageName}" }));
  }

  [Test]
  public async Task AnEarlierLibraryIsLinkedEvenWhenNoHostHasOne()
  {
    using var cdn = new FakeManifestServer();
    InstallClient(6);
    InstallLibrary(5);

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 5"));
  }

  [Test]
  public async Task ALinkToSomewhereElseIsReplaced()
  {
    using var cdn = new FakeManifestServer();
    InstallClient(5);
    InstallLibrary(5);
    File.CreateSymbolicLink(LinkPath, Path.Join(home, "gone"));

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 5"));
  }

  [Test]
  public async Task AFolderInTheLinksPlaceIsLeftAlone()
  {
    using var cdn = new FakeManifestServer();
    InstallClient(5);
    InstallLibrary(5);
    Directory.CreateDirectory(LinkPath);
    File.WriteAllText(Path.Join(LinkPath, "steamclient.so"), "put there by hand");

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("put there by hand"));
    Assert.That(cdn.Requests, Is.Empty);
  }

  [Test]
  public async Task AReplacementCutShortPutsTheEarlierLibraryBack()
  {
    using var cdn = new FakeManifestServer();
    InstallClient(6);
    InstallLibrary(5, ".linuxarm64-old");

    await Update(cdn);

    Assert.That(Linked, Is.EqualTo("library 5"));
  }

  [Test]
  public async Task ALaunchDuringASetupsDownloadUsesItsLibrary()
  {
    using var cdn = new FakeManifestServer();
    Serve(cdn, 5);
    InstallClient(5);

    await Task.WhenAll(Update(cdn), Update(cdn));

    Assert.That(cdn.Requests, Is.EqualTo(new[] { $"/{ManifestName}", $"/{PackageName}" }));
    Assert.That(Linked, Is.EqualTo("library 5"));
  }
}
