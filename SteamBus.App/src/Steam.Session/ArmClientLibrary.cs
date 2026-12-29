using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;

// Proton for Arm loads Steam's client library from ~/.steam/sdkarm64, which the x86 client run through box64 never
// installs. Without it a game cannot reach the running client. Valve publishes it with its Arm client.
public static class ArmClientLibrary
{
    private const string PLATFORM = "linuxarm64";
    private const string PACKAGE = "bins_sdk_linuxarm64_linuxarm64";
    private const string LIBRARY = "steamclient.so";
    // The client version the library came with
    private const string VERSION_FILE = "client-version";

    // About 17 MB per client version
    private static readonly TimeSpan DOWNLOAD_TIMEOUT = TimeSpan.FromMinutes(5);
    // A launch waits for what the setup did not get: a game needs a library, but can do with an earlier one
    private static readonly TimeSpan LAUNCH_WAIT = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LAUNCH_REPLACE_WAIT = TimeSpan.FromSeconds(15);
    // A host that sends nothing for this long is given up on for the next one
    private static readonly TimeSpan STALL_TIMEOUT = TimeSpan.FromSeconds(5);

    private static readonly HttpClient http = new();

    // A launch can come while an earlier download still runs
    private static readonly SemaphoreSlim updating = new(1, 1);

    public static Task UpdateForSetup(string steamRoot, string steamLinks) =>
        Update(steamRoot, steamLinks, ClientVersionCheck.HOSTS, DOWNLOAD_TIMEOUT, STALL_TIMEOUT);

    public static Task UpdateForLaunch(string steamRoot, string steamLinks) =>
        Update(steamRoot, steamLinks, ClientVersionCheck.HOSTS, HasLibrary(steamRoot) ? LAUNCH_REPLACE_WAIT : LAUNCH_WAIT, STALL_TIMEOUT);

    // Returns after the wait at the latest. A download that takes longer carries on, for the next launch.
    internal static async Task Update(string steamRoot, string steamLinks, IReadOnlyList<Uri> hosts, TimeSpan wait, TimeSpan stallTimeout)
    {
        try
        {
            await Update(steamRoot, steamLinks, hosts, stallTimeout).WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("The Arm Steam client library is still being downloaded, not waiting any longer");
        }
    }

    // Keeps the library at the installed client's version and linked. A failure leaves an earlier library in place.
    private static async Task Update(string steamRoot, string steamLinks, IReadOnlyList<Uri> hosts, TimeSpan stallTimeout)
    {
        await updating.WaitAsync();
        try
        {
            using var deadline = new CancellationTokenSource(DOWNLOAD_TIMEOUT);
            RestoreReplaced(steamRoot);
            // A launch that stops waiting needs the earlier library linked by then
            var linked = LinkLibrary(steamRoot, steamLinks);
            foreach (var host in hosts)
            {
                try
                {
                    await UpdateFrom(host, steamRoot, stallTimeout, deadline.Token);
                    break;
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"Could not install the Arm Steam client library from {host}: {e.Message}");
                    if (deadline.IsCancellationRequested) break;
                }
            }
            if (!linked) LinkLibrary(steamRoot, steamLinks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not set up the Arm Steam client library: {e.Message}");
        }
        finally
        {
            updating.Release();
        }
    }

    private static async Task UpdateFrom(Uri host, string steamRoot, TimeSpan stallTimeout, CancellationToken cancel)
    {
        var hasLibrary = HasLibrary(steamRoot);
        var clientVersion = ClientVersionCheck.Installed(steamRoot)?.Version;
        if (hasLibrary && InstalledVersion(steamRoot) == clientVersion) return;

        var name = ClientVersionCheck.ManifestName(ClientVersionCheck.Branch(steamRoot), PLATFORM);
        var text = Encoding.UTF8.GetString(await Download(new Uri(host, name), stallTimeout, cancel));
        var version = ClientVersionCheck.ParseVersion(text) ?? throw new InvalidDataException($"{name} has no version");

        // Valve only serves the latest version: a client yet to update keeps the library it has
        if (!hasLibrary || version == clientVersion)
            await Install(host, KeyValue.LoadFromString(text)![PACKAGE], version, steamRoot, stallTimeout, cancel);
    }

    private static async Task<byte[]> Download(Uri url, TimeSpan stallTimeout, CancellationToken cancel)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(stallTimeout);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        response.EnsureSuccessStatusCode();

        using var body = await response.Content.ReadAsStreamAsync(stall.Token);
        using var received = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await body.ReadAsync(buffer, stall.Token)) > 0)
        {
            received.Write(buffer, 0, count);
            stall.CancelAfter(stallTimeout);
        }
        return received.ToArray();
    }

    private static bool HasLibrary(string steamRoot) => File.Exists(Path.Join(steamRoot, PLATFORM, LIBRARY));

    private static ulong? InstalledVersion(string steamRoot)
    {
        var path = Path.Join(steamRoot, PLATFORM, VERSION_FILE);
        return File.Exists(path) && ulong.TryParse(File.ReadAllText(path), out var version) ? version : null;
    }

    private static async Task Install(Uri host, KeyValue package, ulong version, string steamRoot, TimeSpan stallTimeout, CancellationToken cancel)
    {
        var file = package["file"].Value ?? throw new InvalidDataException($"The manifest has no {PACKAGE}");
        var archive = await Download(new Uri(host, file), stallTimeout, cancel);
        if (!Convert.ToHexString(SHA256.HashData(archive)).Equals(package["sha2"].Value, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{file} does not match its checksum");

        var staging = Path.Join(steamRoot, $".{PLATFORM}-new");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        using (var zip = new ZipArchive(new MemoryStream(archive)))
            zip.ExtractToDirectory(staging);

        var unpacked = Path.Join(staging, PLATFORM);
        if (!File.Exists(Path.Join(unpacked, LIBRARY))) throw new InvalidDataException($"{file} has no {LIBRARY}");
        File.WriteAllText(Path.Join(unpacked, VERSION_FILE), version.ToString());

        Replace(steamRoot, unpacked);
        Directory.Delete(staging, true);
        Console.WriteLine($"Installed the Arm Steam client library, version {version}");
    }

    // The earlier library is only deleted once the new one is in its place
    private static void Replace(string steamRoot, string unpacked)
    {
        var folder = Path.Join(steamRoot, PLATFORM);
        var replaced = ReplacedFolder(steamRoot);
        if (Directory.Exists(replaced)) Directory.Delete(replaced, true);
        if (Directory.Exists(folder)) Directory.Move(folder, replaced);
        try
        {
            Directory.Move(unpacked, folder);
        }
        catch (Exception)
        {
            RestoreReplaced(steamRoot);
            throw;
        }
        if (Directory.Exists(replaced)) Directory.Delete(replaced, true);
    }

    // Puts the earlier library back when a replacement was cut short
    private static void RestoreReplaced(string steamRoot)
    {
        var folder = Path.Join(steamRoot, PLATFORM);
        var replaced = ReplacedFolder(steamRoot);
        if (!Directory.Exists(folder) && Directory.Exists(replaced)) Directory.Move(replaced, folder);
    }

    private static string ReplacedFolder(string steamRoot) => Path.Join(steamRoot, $".{PLATFORM}-old");

    private static bool LinkLibrary(string steamRoot, string steamLinks)
    {
        if (!HasLibrary(steamRoot)) return false;
        Link(Path.Join(steamRoot, PLATFORM), Path.Join(steamLinks, "sdkarm64"));
        return true;
    }

    private static void Link(string folder, string link)
    {
        var info = new FileInfo(link);
        if (info.LinkTarget == folder) return;
        if (info.LinkTarget == null && Directory.Exists(link))
        {
            // Someone put it there, and it may hold a library that works
            Console.Error.WriteLine($"{link} is a folder, not a link to {folder}. Games use what is in it until it is removed.");
            return;
        }
        info.Delete();
        File.CreateSymbolicLink(link, folder);
    }
}
