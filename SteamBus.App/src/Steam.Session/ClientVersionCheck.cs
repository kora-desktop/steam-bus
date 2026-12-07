using System.Globalization;
using SteamKit2;

// How the installed Steam client compares with the latest one on Valve's update hosts
public enum ClientVersionState
{
    // No answer: nothing to compare, or no host answered in time
    Unknown,
    UpToDate,
    Outdated,
}

// Asks Valve's update hosts for the client manifest the bootstrapper would download, without starting the client.
// The bootstrapper keeps a copy of each manifest it installed in package/, so the two versions compare directly.
public static class ClientVersionCheck
{
    // Opening Play's Steam page waits on this, past it the 6 hour rule decides
    public static readonly TimeSpan TIMEOUT = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HOST_TIMEOUT = TimeSpan.FromSeconds(1);

    // The bootstrapper's own hosts, the one built into it first
    public static readonly Uri[] HOSTS =
    [
        new("https://client-update.steamstatic.com/"),
        new("https://client-update.akamai.steamstatic.com/"),
        new("https://client-update.fastly.steamstatic.com/"),
    ];

    // The 64-bit client updates itself once installed, the 32-bit one only before that
    private static readonly string[] PLATFORMS = ["steamrt64", "ubuntu12"];

    private static readonly HttpClient http = new();

    // The beta the client is opted into, null for the public branch
    public static string? Branch(string steamRoot)
    {
        try
        {
            var branch = File.ReadAllText(Path.Join(steamRoot, "package", "beta")).Trim();
            return branch.Length > 0 ? branch : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string ManifestName(string? branch, string platform) =>
        branch == null ? $"steam_client_{platform}" : $"steam_client_{branch}_{platform}";

    // The manifest of the client that runs on this branch and the version installed from it
    public static (string Name, ulong Version)? Installed(string steamRoot)
    {
        var branch = Branch(steamRoot);
        foreach (var platform in PLATFORMS)
        {
            var name = ManifestName(branch, platform);
            string text;
            try
            {
                text = File.ReadAllText(Path.Join(steamRoot, "package", $"{name}.manifest"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            return ParseVersion(text) is ulong version ? (name, version) : null;
        }
        return null;
    }

    // "ubuntu12" { "version" "1792618285" ... }
    public static ulong? ParseVersion(string manifest)
    {
        try
        {
            var root = KeyValue.LoadFromString(manifest);
            return ulong.TryParse(root?["version"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // What the installed client's packages weigh, from the sizes its manifest lists: 0 when it lists none
    public static ulong PackageSize(string steamRoot, string manifestName)
    {
        try
        {
            var root = KeyValue.LoadFromString(File.ReadAllText(Path.Join(steamRoot, "package", $"{manifestName}.manifest")));
            return root?.Children.Aggregate(0UL, (total, package) =>
                ulong.TryParse(package["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? total + size : total) ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static Task<ClientVersionState> CheckAsync(string steamRoot) => CheckAsync(steamRoot, HOSTS, TIMEOUT);

    public static async Task<ClientVersionState> CheckAsync(string steamRoot, IReadOnlyList<Uri> hosts, TimeSpan timeout)
    {
        if (Installed(steamRoot) is not { } current)
        {
            Console.WriteLine("No installed Steam client manifest to compare with");
            return ClientVersionState.Unknown;
        }
        var (name, installed) = current;

        using var deadline = new CancellationTokenSource(timeout);
        foreach (var host in hosts)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(HOST_TIMEOUT);
            try
            {
                var url = new Uri(host, name);
                using var response = await http.GetAsync(url, attempt.Token);
                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"Steam client manifest {url} answered {(int)response.StatusCode}");
                    continue;
                }
                if (ParseVersion(await response.Content.ReadAsStringAsync(attempt.Token)) is not ulong latest)
                {
                    Console.WriteLine($"Steam client manifest {url} has no version");
                    continue;
                }

                Console.WriteLine($"Steam client {name} installed version {installed}, latest {latest}");
                return latest > installed ? ClientVersionState.Outdated : ClientVersionState.UpToDate;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                Console.WriteLine($"Could not read the Steam client manifest from {host}: {e.Message}");
                if (deadline.IsCancellationRequested) break;
            }
        }
        return ClientVersionState.Unknown;
    }
}
