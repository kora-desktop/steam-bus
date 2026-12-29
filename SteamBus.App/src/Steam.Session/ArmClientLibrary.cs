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

    // A launch waits on this once per client version, for a download of about 17 MB
    private static readonly TimeSpan TIMEOUT = TimeSpan.FromSeconds(60);

    private static readonly HttpClient http = new();

    // Keeps the library at the installed client's version. A failure leaves an earlier library in place.
    public static async Task Update(string steamRoot, string steamLinks)
    {
        using var deadline = new CancellationTokenSource(TIMEOUT);
        foreach (var host in ClientVersionCheck.HOSTS)
        {
            try
            {
                await UpdateFrom(host, steamRoot, steamLinks, deadline.Token);
                return;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Could not install the Arm Steam client library from {host}: {e.Message}");
                if (deadline.IsCancellationRequested) return;
            }
        }
    }

    internal static async Task UpdateFrom(Uri host, string steamRoot, string steamLinks, CancellationToken cancel)
    {
        var folder = Path.Join(steamRoot, PLATFORM);
        var hasLibrary = File.Exists(Path.Join(folder, LIBRARY));
        var clientVersion = ClientVersionCheck.Installed(steamRoot)?.Version;

        if (!hasLibrary || InstalledVersion(folder) != clientVersion)
        {
            var name = ClientVersionCheck.ManifestName(ClientVersionCheck.Branch(steamRoot), PLATFORM);
            var text = await http.GetStringAsync(new Uri(host, name), cancel);
            var version = ClientVersionCheck.ParseVersion(text) ?? throw new InvalidDataException($"{name} has no version");

            // Valve only serves the latest version: a client yet to update keeps the library it has
            if (!hasLibrary || version == clientVersion)
                await Install(host, KeyValue.LoadFromString(text)![PACKAGE], version, steamRoot, folder, cancel);
        }

        Link(folder, Path.Join(steamLinks, "sdkarm64"));
    }

    private static ulong? InstalledVersion(string folder)
    {
        var path = Path.Join(folder, VERSION_FILE);
        return File.Exists(path) && ulong.TryParse(File.ReadAllText(path), out var version) ? version : null;
    }

    private static async Task Install(Uri host, KeyValue package, ulong version, string steamRoot, string folder, CancellationToken cancel)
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

        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.Move(unpacked, folder);
        Directory.Delete(staging, true);
        Console.WriteLine($"Installed the Arm Steam client library, version {version}");
    }

    private static void Link(string folder, string link)
    {
        var info = new FileInfo(link);
        if (info.LinkTarget == folder) return;
        info.Delete();
        File.CreateSymbolicLink(link, folder);
    }
}
