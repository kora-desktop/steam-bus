using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SteamBus.Tests.Session;

public class ClientVersionCheckTests
{
  static readonly DateTime Now = new(2026, 12, 3, 16, 0, 0, DateTimeKind.Utc);
  static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(2);

  // As Valve serves it and the bootstrapper keeps a copy of it in package/
  static string Manifest(string platform, ulong version) =>
    $"\"{platform}\"\n{{\n\t\"version\"\t\t\"{version}\"\n\t\"tenfoot_images_all\"\n\t{{\n\t\t\"file\"\t\t\"tenfoot_images_all.zip.86419c7a\"\n\t\t\"size\"\t\t\"6582204\"\n\t}}\n}}\n";

  static string SteamRoot(params (string Manifest, string Platform, ulong Version)[] installed)
  {
    var root = Directory.CreateTempSubdirectory("steambus-root-").FullName;
    Directory.CreateDirectory(Path.Join(root, "package"));
    foreach (var (manifest, platform, version) in installed)
      File.WriteAllText(Path.Join(root, "package", $"{manifest}.manifest"), Manifest(platform, version));
    return root;
  }

  // What opening Play's Steam page decides, with the last check 7 hours old unless given
  static async Task<ClientSetupNeed> Open(string root, IReadOnlyList<Uri> hosts, double lastCheckedHoursAgo = -7)
  {
    var version = await ClientVersionCheck.CheckAsync(root, hosts, CheckTimeout);
    return ClientSetup.Need(false, false, false, true, version, Now.AddHours(lastCheckedHoursAgo), Now);
  }

  static Uri Unreachable()
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var address = new Uri($"http://{listener.LocalEndpoint}/");
    listener.Stop();
    return address;
  }

  [Test]
  public async Task AnUpToDateClientIsNotStartedEvenWhenItsLastCheckIsOld()
  {
    using var cdn = new FakeManifestServer();
    cdn.Manifests["steam_client_steamrt64"] = Manifest("steamrt64", 1794536281);
    var root = SteamRoot(("steam_client_steamrt64", "steamrt64", 1794536281), ("steam_client_ubuntu12", "ubuntu12", 1792618285));

    Assert.That(await Open(root, [cdn.Address]), Is.EqualTo(ClientSetupNeed.UpToDate));
    // The 64-bit client's manifest, the 32-bit one only matters before it is installed
    Assert.That(cdn.Requests, Is.EqualTo(new[] { "/steam_client_steamrt64" }));
  }

  [Test]
  public async Task ANewerClientRunsSetupEvenRightAfterACheck()
  {
    using var cdn = new FakeManifestServer();
    cdn.Manifests["steam_client_steamrt64"] = Manifest("steamrt64", 1794600000);
    var root = SteamRoot(("steam_client_steamrt64", "steamrt64", 1794536281));

    Assert.That(await Open(root, [cdn.Address], lastCheckedHoursAgo: -1), Is.EqualTo(ClientSetupNeed.Run));
  }

  [Test]
  public async Task WithTheUpdateHostsDownTheLastCheckDecides()
  {
    var root = SteamRoot(("steam_client_steamrt64", "steamrt64", 1794536281));
    Uri[] down = [Unreachable(), Unreachable()];

    Assert.That(await Open(root, down, lastCheckedHoursAgo: -1), Is.EqualTo(ClientSetupNeed.RecentlyChecked));
    Assert.That(await Open(root, down, lastCheckedHoursAgo: -7), Is.EqualTo(ClientSetupNeed.Run));
  }

  [Test]
  public async Task AHostThatDoesNotAnswerIsGivenUpOnInTime()
  {
    using var cdn = new FakeManifestServer { Hangs = true };
    var root = SteamRoot(("steam_client_steamrt64", "steamrt64", 1794536281));

    var clock = Stopwatch.StartNew();
    var version = await ClientVersionCheck.CheckAsync(root, [cdn.Address, cdn.Address, cdn.Address], TimeSpan.FromMilliseconds(500));

    Assert.That(version, Is.EqualTo(ClientVersionState.Unknown));
    Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1.5)));
  }

  [Test]
  public async Task AFailingHostFallsBackToTheNext()
  {
    using var broken = new FakeManifestServer();
    broken.Manifests["steam_client_steamrt64"] = "<html>Bad gateway</html>";
    using var missing = new FakeManifestServer();
    using var cdn = new FakeManifestServer();
    cdn.Manifests["steam_client_steamrt64"] = Manifest("steamrt64", 1794600000);
    var root = SteamRoot(("steam_client_steamrt64", "steamrt64", 1794536281));

    var version = await ClientVersionCheck.CheckAsync(root, [Unreachable(), broken.Address, missing.Address, cdn.Address], CheckTimeout);

    Assert.That(version, Is.EqualTo(ClientVersionState.Outdated));
    Assert.That(missing.Requests, Is.EqualTo(new[] { "/steam_client_steamrt64" }));
  }

  [Test]
  public async Task ABetaClientIsComparedWithItsBranch()
  {
    using var cdn = new FakeManifestServer();
    cdn.Manifests["steam_client_steamrt64"] = Manifest("steamrt64", 1794600000);
    cdn.Manifests["steam_client_publicbeta_steamrt64"] = Manifest("steamrt64", 1794536281);
    var root = SteamRoot(
      ("steam_client_steamrt64", "steamrt64", 1794000000),
      ("steam_client_publicbeta_steamrt64", "steamrt64", 1794536281));
    File.WriteAllText(Path.Join(root, "package", "beta"), "publicbeta\n");

    Assert.That(await Open(root, [cdn.Address]), Is.EqualTo(ClientSetupNeed.UpToDate));
    Assert.That(cdn.Requests, Is.EqualTo(new[] { "/steam_client_publicbeta_steamrt64" }));
  }

  [Test]
  public async Task AClientNotYetOnSixtyFourBitsIsComparedWithItsThirtyTwoBitManifest()
  {
    using var cdn = new FakeManifestServer();
    cdn.Manifests["steam_client_ubuntu12"] = Manifest("ubuntu12", 1792618285);
    var root = SteamRoot(("steam_client_ubuntu12", "ubuntu12", 1792618285));

    Assert.That(await Open(root, [cdn.Address]), Is.EqualTo(ClientSetupNeed.UpToDate));
    Assert.That(cdn.Requests, Is.EqualTo(new[] { "/steam_client_ubuntu12" }));
  }

  [Test]
  public async Task NoInstalledManifestAsksNoHost()
  {
    using var cdn = new FakeManifestServer();
    var root = SteamRoot();

    Assert.That(await ClientVersionCheck.CheckAsync(root, [cdn.Address], CheckTimeout), Is.EqualTo(ClientVersionState.Unknown));
    Assert.That(cdn.Requests, Is.Empty);
  }

  [Test]
  public void AClientThatIsNotInstalledIsSetUpWhateverTheHostsSay()
  {
    Assert.That(ClientSetup.Need(false, false, false, false, ClientVersionState.UpToDate, Now, Now), Is.EqualTo(ClientSetupNeed.Run));
  }

  [Test]
  public void TheVersionIsReadFromTheManifest()
  {
    Assert.That(ClientVersionCheck.ParseVersion(Manifest("ubuntu12", 1792618285)), Is.EqualTo(1792618285));
    Assert.That(ClientVersionCheck.ParseVersion("\"ubuntu12\"\n{\n}\n"), Is.Null);
    Assert.That(ClientVersionCheck.ParseVersion("<html>Bad gateway</html>"), Is.Null);
  }
}

// Valve's client update host on localhost: serves manifests and packages by name, 404 for the rest.
sealed class FakeManifestServer : IDisposable
{
  readonly TcpListener listener = new(IPAddress.Loopback, 0);
  readonly CancellationTokenSource stop = new();
  readonly ConcurrentQueue<string> requests = new();

  public FakeManifestServer()
  {
    listener.Start();
    Address = new Uri($"http://{listener.LocalEndpoint}/");
    _ = Task.Run(AcceptLoop);
  }

  public Uri Address { get; }
  public ConcurrentDictionary<string, string> Manifests { get; } = new();
  public ConcurrentDictionary<string, byte[]> Packages { get; } = new();
  // Reads requests and never answers
  public bool Hangs { get; init; }
  // Sends half of a package, and the rest once this completes
  public Task? PackageRest { get; init; }
  public string[] Requests => requests.ToArray();

  public void Dispose()
  {
    stop.Cancel();
    listener.Stop();
  }

  async Task AcceptLoop()
  {
    while (!stop.IsCancellationRequested)
    {
      TcpClient client;
      try
      {
        client = await listener.AcceptTcpClientAsync(stop.Token);
      }
      catch (Exception)
      {
        return;
      }
      _ = Task.Run(() => Answer(client));
    }
  }

  async Task Answer(TcpClient client)
  {
    using (client)
    {
      try
      {
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var path = (await reader.ReadLineAsync())?.Split(' ')[1] ?? "";
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
        {
        }

        requests.Enqueue(path);
        if (Hangs)
        {
          await Task.Delay(Timeout.Infinite, stop.Token);
          return;
        }

        var name = path.TrimStart('/');
        var found = Packages.TryGetValue(name, out var body);
        if (!found && Manifests.TryGetValue(name, out var manifest))
        {
          found = true;
          body = Encoding.UTF8.GetBytes(manifest);
        }
        body ??= Encoding.UTF8.GetBytes("not found");
        var head = $"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        var sent = 0;
        if (PackageRest != null && Packages.ContainsKey(name))
        {
          sent = body.Length / 2;
          await stream.WriteAsync(body.AsMemory(0, sent));
          await PackageRest.WaitAsync(stop.Token);
        }
        await stream.WriteAsync(body.AsMemory(sent));
      }
      catch (Exception)
      {
        // The client gave up
      }
    }
  }
}
