using System.Globalization;
using Playtron.Plugin;
using Xdg.Directories;

// What a request to set up the Steam client has to do
public enum ClientSetupNeed
{
    // A setup is already running, it reports its own end
    AlreadyRunning,
    // The client is updating itself, that update reports its own end
    Updating,
    // A running client keeps itself up to date, stopping it would only cost a restart
    ClientRunning,
    // Valve's update hosts have no newer client than the installed one
    UpToDate,
    // No update host answered, and the installed client was found up to date a short while ago
    RecentlyChecked,
    // Start the client, which installs or updates itself
    Run,
}

public static class ClientSetup
{
    // As long as a sign-in's client sync is skipped after the last one
    public static readonly TimeSpan CHECK_VALID_FOR = TimeSpan.FromHours(6);

    // What leaves the client alone before its version is asked for
    public static ClientSetupNeed? Busy(bool setupRunning, bool updating, bool clientRunning)
    {
        if (setupRunning) return ClientSetupNeed.AlreadyRunning;
        if (updating) return ClientSetupNeed.Updating;
        if (clientRunning) return ClientSetupNeed.ClientRunning;
        return null;
    }

    // Starting the client takes it down and up again, about 40 s, so it is only done when it can change something
    public static ClientSetupNeed Need(bool setupRunning, bool updating, bool clientRunning, bool installed, ClientVersionState version, DateTime? lastChecked, DateTime now)
    {
        if (Busy(setupRunning, updating, clientRunning) is ClientSetupNeed busy) return busy;
        if (!installed) return ClientSetupNeed.Run;
        if (version == ClientVersionState.UpToDate) return ClientSetupNeed.UpToDate;
        if (version == ClientVersionState.Outdated) return ClientSetupNeed.Run;
        if (lastChecked is DateTime checkedAt && checkedAt <= now && now - checkedAt < CHECK_VALID_FOR)
            return ClientSetupNeed.RecentlyChecked;
        return ClientSetupNeed.Run;
    }

    // -forcesteamupdate for a client that may be outdated. Unreachable update hosts (Unknown) still start the client, checked in the
    // VM: its own check fails and it carries on. A fresh install checks anyway.
    public static bool ForceUpdateCheck(bool installed, ClientVersionState version) =>
        installed && version != ClientVersionState.UpToDate;

    // A client that starts and finds nothing to update only proves it is current when the version check had an answer.
    // Without one the next setup asks again, instead of trusting the client for 6 hours.
    public static bool CheckProvesCurrent(bool installed, ClientVersionState version) =>
        !installed || version != ClientVersionState.Unknown;

    // The bootstrapper alone has no steamclient.so, an installed client has one
    public static bool IsInstalled(string steamRoot) =>
        new[] { "ubuntu12_32", "ubuntu12_64", "linux64" }.Any(dir => File.Exists(Path.Join(steamRoot, dir, "steamclient.so")));

    // The client's install record outlives its files, e.g. a deleted Steam folder, which only a new setup puts back
    public static InstalledAppDescription[] Present(InstalledAppDescription[] dependencies, string steamRoot) =>
        IsInstalled(steamRoot)
            ? dependencies
            : dependencies.Where(dependency => dependency.AppId != SteamClientApp.STEAM_CLIENT_APP_ID.ToString()).ToArray();

    public static string CheckedStampPath() =>
        Path.Join(BaseDirectory.DataHome, "steambus", "tools", "steam", "last-check");

    public static DateTime? LastChecked(string path)
    {
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static void MarkChecked(string path, DateTime now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new DateTimeOffset(now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not record the Steam client check: {e.Message}");
        }
    }

    public static void ForgetCheck(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
