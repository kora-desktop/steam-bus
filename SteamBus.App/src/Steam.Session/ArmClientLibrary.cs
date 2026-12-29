using System.IO.Compression;
using System.Security.Cryptography;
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

    // A client setup downloads about 17 MB per client version in the background
    public static readonly TimeSpan SETUP_TIMEOUT = TimeSpan.FromMinutes(5);
    // A launch waits for what the setup did not get: a game needs a library, but can do with an earlier one
    public static readonly TimeSpan LAUNCH_TIMEOUT = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LAUNCH_REPLACE_TIMEOUT = TimeSpan.FromSeconds(15);
    // A host that does not answer leaves time for the next one
    internal static readonly TimeSpan MANIFEST_TIMEOUT = TimeSpan.FromSeconds(3);

    private static readonly HttpClient http = new();

    // A launch can come while a client setup still downloads
    private static readonly SemaphoreSlim updating = new(1, 1);

    public static Task UpdateForSetup(string steamRoot, string steamLinks) =>
        Update(steamRoot, steamLinks, ClientVersionCheck.HOSTS, SETUP_TIMEOUT, MANIFEST_TIMEOUT);

    public static Task UpdateForLaunch(string steamRoot, string steamLinks) =>
        Update(steamRoot, steamLinks, ClientVersionCheck.HOSTS, HasLibrary(steamRoot) ? LAUNCH_REPLACE_TIMEOUT : LAUNCH_TIMEOUT, MANIFEST_TIMEOUT);

    // Keeps the library at the installed client's version and linked. A failure leaves an earlier library in place.
    internal static async Task Update(string steamRoot, string steamLinks, IReadOnlyList<Uri> hosts, TimeSpan timeout, TimeSpan manifestTimeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await updating.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("The Arm Steam client library is still being downloaded, not waiting any longer");
            return;
        }

        try
        {
            RestoreReplaced(steamRoot);
            foreach (var host in hosts)
            {
                try
                {
                    await UpdateFrom(host, steamRoot, manifestTimeout, deadline.Token);
                    break;
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"Could not install the Arm Steam client library from {host}: {e.Message}");
                    if (deadline.IsCancellationRequested) break;
                }
            }

            // Whatever the hosts said, an earlier library has to be linked too
            if (HasLibrary(steamRoot)) Link(Path.Join(steamRoot, PLATFORM), Path.Join(steamLinks, "sdkarm64"));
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

    private static async Task UpdateFrom(Uri host, string steamRoot, TimeSpan manifestTimeout, CancellationToken cancel)
    {
        var hasLibrary = HasLibrary(steamRoot);
        var clientVersion = ClientVersionCheck.Installed(steamRoot)?.Version;
        if (hasLibrary && InstalledVersion(steamRoot) == clientVersion) return;

        var name = ClientVersionCheck.ManifestName(ClientVersionCheck.Branch(steamRoot), PLATFORM);
        string text;
        using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            attempt.CancelAfter(manifestTimeout);
            text = await http.GetStringAsync(new Uri(host, name), attempt.Token);
        }
        var version = ClientVersionCheck.ParseVersion(text) ?? throw new InvalidDataException($"{name} has no version");

        // Valve only serves the latest version: a client yet to update keeps the library it has
        if (!hasLibrary || version == clientVersion)
            await Install(host, KeyValue.LoadFromString(text)![PACKAGE], version, steamRoot, cancel);
    }

    private static bool HasLibrary(string steamRoot) => File.Exists(Path.Join(steamRoot, PLATFORM, LIBRARY));

    private static ulong? InstalledVersion(string steamRoot)
    {
        var path = Path.Join(steamRoot, PLATFORM, VERSION_FILE);
        return File.Exists(path) && ulong.TryParse(File.ReadAllText(path), out var version) ? version : null;
    }

    private static async Task Install(Uri host, KeyValue package, ulong version, string steamRoot, CancellationToken cancel)
    {
        var file = package["file"].Value ?? throw new InvalidDataException($"The manifest has no {PACKAGE}");
        var archive = await http.GetByteArrayAsync(new Uri(host, file), cancel);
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
