using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Playtron.Plugin;
using Steam.Config;
using Steam.Content;
using Steam.Session;
using SteamKit2;
using Tmds.DBus;

public class InstallOptionsExtended : InstallOptions
{
    public uint appId = 0;
    public string installDir = "";
    public (uint DepotId, ulong ManifestId)[] depotIds = [];
    public bool isUpdatePending = false;
}

public enum Universe
{
    Individual = 0,
    Public = 1,
    Beta = 2,
    Internal = 3,
    Dev = 4,
    Rc = 5,
}

public enum StateFlags
{
    Invalid = 0,
    Uninstalled = 1 << 0,            // 1
    UpdateRequired = 1 << 1,         // 2
    FullyInstalled = 1 << 2,         // 4
    Encrypted = 1 << 3,              // 8
    Locked = 1 << 4,                 // 16
    FilesMissing = 1 << 5,           // 32
    AppRunning = 1 << 6,             // 64
    FilesCorrupt = 1 << 7,           // 128
    UpdateRunning = 1 << 8,          // 256
    UpdatePaused = 1 << 9,           // 512
    UpdateStarted = 1 << 10,         // 1024
    Uninstalling = 1 << 11,          // 2048
    BackupRunning = 1 << 12,         // 4096
    Reconfiguring = 1 << 16,         // 65536
    Validating = 1 << 17,            // 131072
    AddingFiles = 1 << 18,           // 262144
    Preallocating = 1 << 19,         // 524288
    Downloading = 1 << 20,           // 1048576
    Staging = 1 << 21,               // 2097152
    Committing = 1 << 22,            // 4194304
    UpdateStopping = 1 << 23         // 8388608
}


/*
"AppState"
{
        "appid"         "394380"
        "Universe"              "1"
        "name"          "BattleStick"
        "StateFlags"            "4"
        "installdir"            "BattleStick"
        "LastUpdated"           "1737493571"
        "LastPlayed"            "0"
        "SizeOnDisk"            "126911410"
        "StagingSize"           "0"
        "buildid"               "1136323"
        "LastOwner"             "76561197999515283"
        "UpdateResult"          "0"
        "BytesToDownload"               "37841104"
        "BytesDownloaded"               "37841104"
        "BytesToStage"          "126911410"
        "BytesStaged"           "126911410"
        "TargetBuildID"         "1136323"
        "AutoUpdateBehavior"            "0"
        "AllowOtherDownloadsWhileRunning"               "0"
        "ScheduledAutoUpdate"           "0"
        "InstalledDepots"
        {
                "394382"
                {
                        "manifest"              "511842974107429179"
                        "size"          "126911410"
                }
        }
        "UserConfig"
        {
                "language"              "english"
        }
        "MountedConfig"
        {
                "language"              "english"
        }
}
*/
public class DepotConfigStore
{
    public const string KEY_APP_STATE = "AppState";
    public const string KEY_APP_ID = "appid";
    public const string KEY_UNIVERSE = "Universe";
    public const string KEY_NAME = "name";
    public const string KEY_STATE_FLAGS = "StateFlags";
    public const string KEY_INSTALL_DIR = "installdir";
    public const string KEY_LAST_UPDATED = "LastUpdated";
    public const string KEY_LAST_PLAYED = "LastPlayed";
    public const string KEY_SIZE_ON_DISK = "SizeOnDisk";
    public const string KEY_BUILD_ID = "buildid";
    public const string KEY_LAST_OWNER = "LastOwner";
    public const string KEY_UPDATE_RESULT = "UpdateResult";
    public const string KEY_BYTES_TO_DOWNLOAD = "BytesToDownload";
    public const string KEY_BYTES_DOWNLOADED = "BytesDownloaded";
    public const string KEY_BYTES_TO_STAGE = "BytesToStage";
    public const string KEY_BYTES_STAGED = "BytesStaged";
    public const string KEY_TARGET_BUILD_ID = "TargetBuildID";
    public const string KEY_AUTO_UPDATE_BEHAVIOR = "AutoUpdateBehavior";
    public const string KEY_ALLOW_OTHER_DOWNLOADS_WHILE_RUNNING = "AllowOtherDownloadsWhileRunning";
    public const string KEY_SCHEDULED_AUTO_UPDATE = "ScheduledAutoUpdate";
    public const string KEY_FULL_VALIDATE_AFTER_NEXT_UPDATE = "FullValidateAfterNextUpdate";
    public const string KEY_INSTALLED_DEPOTS = "InstalledDepots";
    public const string KEY_INSTALLED_DEPOTS_MANIFEST = "manifest";
    public const string KEY_INSTALLED_DEPOTS_SIZE = "size";
    public const string KEY_INSTALLED_DEPOTS_DLC_APP_ID = "dlcappid";
    public const string KEY_USER_CONFIG = "UserConfig";
    public const string KEY_MOUNTED_CONFIG = "MountedConfig";
    public const string KEY_CONFIG_LANGUAGE = "language";
    public const string KEY_CONFIG_BETA_KEY = "BetaKey";
    public const string KEY_CONFIG_DISABLED_DLC = "DisabledDLC";
    public const string KEY_SHARED_DEPOTS = "SharedDepots";
    public const string KEY_INSTALL_SCRIPTS = "InstallScripts";

    public const string EXTRA_KEY_LATEST_BUILD_ID = "LatestBuildID";
    public const string EXTRA_KEY_OS = "os";

    private List<string>? folders;

    private ConcurrentDictionary<uint, string> manifestPathMap = [];
    private ConcurrentDictionary<uint, KeyValue> manifestMap = [];

    // Path to manifest file specific to SteamBus, if this file is present it means the app has been imported to SteamBus
    private ConcurrentDictionary<uint, string> manifestExtraPathMap = [];
    private ConcurrentDictionary<uint, KeyValue> manifestExtraMap = [];

    private ConcurrentDictionary<uint, UserCompatConfig> accountIdToUserCompatConfig = new();
    private AppInfoCache appInfoCache;

    public SteamSession? steamSession;

    private readonly SemaphoreSlim fileLock = new(1, 1);

    private ConcurrentDictionary<uint, CancellationTokenSource> _moveCancellationTokenMap = [];

    // Names of the directories a move works in, beside the app's own: .steambus-move-<use>-<time>-<directory name>
    private const string MOVE_PREFIX = ".steambus-move-";
    private const string OLD_DIRECTORY = "old";
    private const string REPLACED_DIRECTORY = "replaced";

    DepotConfigStore()
    {
        appInfoCache = new AppInfoCache(AppInfoCache.DefaultPath());
    }

    /// <summary>
    /// Initializes the DepotConfigStore
    /// </summary>
    static public async Task<DepotConfigStore> CreateAsync(List<string>? folders = null)
    {
        var store = new DepotConfigStore();
        store.folders = folders;
        await store.Reload();
        return store;
    }

    /// <summary>
    /// Reloads the depot config store data from all the install directories
    /// </summary>
    /// <returns></returns>
    public async Task Reload()
    {
        var appIdsToRemove = manifestPathMap.Where((entry) => !File.Exists(entry.Value)).Select((entry) => entry.Key);
        foreach (var appId in appIdsToRemove)
        {
            if (ContentDownloader.currentAppIdDownloading == appId) continue;

            manifestMap.Remove(appId, out var _);
            manifestPathMap.Remove(appId, out var _);
            manifestExtraMap.Remove(appId, out var _);
            manifestExtraPathMap.Remove(appId, out var _);
        }

        if (folders != null)
        {
            foreach (var dir in folders)
                await ReloadApps(dir);
            return;
        }

        var libraryFoldersConfig = await LibraryFoldersConfig.CreateAsync();
        var directories = libraryFoldersConfig.GetInstallDirectories();

        foreach (var dir in directories)
        {
            var parentDir = Directory.GetParent(dir)!.FullName;
            await ReloadApps(parentDir);
        }
    }

    public async Task ReloadApps(string dir, bool isRecursing = false)
    {
        var commonDir = Path.Join(dir, "common");
        if (!Directory.Exists(dir) || !Directory.Exists(commonDir))
            return;

        try
        {
            var manifestPaths = Directory.EnumerateFiles(dir).ToList();

            foreach (var manifestPath in manifestPaths ?? [])
            {
                if (!manifestPath.EndsWith(".acf") || manifestPath.Contains(".extra.acf"))
                    continue;

                await ImportApp(manifestPath);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Exception when importing apps from dir:{dir}, err:{exception}");

            if (!isRecursing)
            {
                Console.WriteLine($"Attempting to reload apps again for dir:{dir}");
                await ReloadApps(dir, true);
                return;
            }
        }

        Console.WriteLine($"Depot config store loaded {manifestPathMap.Count} installed apps");
    }

    public async Task<bool> ImportApp(string manifestPath)
    {
        await fileLock.WaitAsync();

        uint appId = 0;

        try
        {
            if (manifestPathMap.Any((pair) => pair.Value == manifestPath))
                return false;

            var manifestExtraPath = manifestPath.Replace(".acf", ".extra.acf");

            var manifestData = await File.ReadAllTextAsync(manifestPath);
            if (string.IsNullOrEmpty(manifestData))
                return false;

            var data = KeyValue.LoadFromString(manifestData);
            if (data == null)
                return false;

            appId = data["appid"].AsUnsignedInteger();
            if (appId == 0)
                return false;

            // Check if install dir exists, and if not, delete dangling manifest files
            var installDir = GetInstallDirectory(manifestPath, data);
            if (!Directory.Exists(installDir))
            {
                if (File.Exists(manifestPath))
                    File.Delete(manifestPath);

                if (File.Exists(manifestExtraPath))
                    File.Delete(manifestExtraPath);

                return false;
            }

            if (File.Exists(manifestExtraPath))
            {
                var manifestExtraData = await File.ReadAllTextAsync(manifestExtraPath);
                if (string.IsNullOrEmpty(manifestExtraData))
                    return false;

                var extraData = KeyValue.LoadFromString(manifestExtraData);
                if (extraData == null)
                    return false;

                manifestExtraMap.TryAdd(appId, extraData);
            }
            else
            {
                var extraData = new KeyValue(KEY_APP_STATE);
                extraData.SaveToFileWithAtomicRename(manifestExtraPath);
                manifestExtraMap.TryAdd(appId, extraData);
            }

            manifestMap.TryAdd(appId, data);
            manifestPathMap.TryAdd(appId, manifestPath);
            manifestExtraPathMap.TryAdd(appId, manifestExtraPath);

            return true;
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Error when importing app, err:{err}");
            return false;
        }
        finally
        {
            fileLock.Release();

            if (appId != 0)
                VerifyAppsStateFlag(appId);
        }
    }

    /// <summary>
    /// Verifies the app state flags and make sure to normalize it if needed to avoid unwanted flags
    /// </summary>
    public void VerifyAppsStateFlag()
    {
        foreach (var pair in manifestMap)
            VerifyAppsStateFlag(pair.Key, pair.Value);
    }

    /// <summary>
    /// Verifies the app state flags and make sure to normalize it if needed to avoid unwanted flags
    /// </summary>
    public void VerifyAppsStateFlag(uint appId)
    {
        if (manifestMap.TryGetValue(appId, out var data))
            VerifyAppsStateFlag(appId, data);
    }

    /// <summary>
    /// Verifies the app state flags and make sure to normalize it if needed to avoid unwanted flags
    /// </summary>
    public void VerifyAppsStateFlag(uint appId, KeyValue data)
    {
        if (!manifestPathMap.ContainsKey(appId))
            return;

        var normalizedStateFlags = GetNormalizedStateFlags(appId);
        if (data[KEY_STATE_FLAGS]?.AsUnsignedInteger() != normalizedStateFlags)
        {
            WithLock(() =>
            {
                data[KEY_STATE_FLAGS] = new KeyValue(KEY_STATE_FLAGS, normalizedStateFlags.ToString());
                data.SaveToFileWithAtomicRename(manifestPathMap[appId]);
            });
        }
    }

    public void VerifyAppsOsConfig(uint accountId)
    {
        var globalConfig = new GlobalConfig(GlobalConfig.DefaultPath());
        var userCompatConfig = accountId == 0 ? null : new UserCompatConfig(UserCompatConfig.DefaultPath(accountId));

        foreach (var appId in manifestMap.Keys)
            VerifyAppsOsConfig(globalConfig, userCompatConfig, appId);

        globalConfig.Save();
        userCompatConfig?.Save();
    }

    public void VerifyAppsOsConfig(GlobalConfig globalConfig, UserCompatConfig? userCompatConfig, uint appId)
    {
        var installedOs = TryGetOsFromDepots(appId);
        if (installedOs == null && manifestExtraMap.TryGetValue(appId, out var extraData))
            installedOs = extraData[EXTRA_KEY_OS].AsString();

        var defaultOs = ContentDownloader.GetSteamOS();

        if (installedOs != null)
        {
            if (userCompatConfig != null)
                userCompatConfig.SetPlatformOverride(appId, defaultOs, installedOs);

            if (installedOs == "windows" && defaultOs != installedOs)
                globalConfig.SetProton9CompatForApp(appId);
            else
                globalConfig.RemoveCompatForApp(appId);

            if (manifestExtraMap.TryGetValue(appId, out var data) && data[EXTRA_KEY_OS].AsString() != installedOs)
            {
                WithLock(() =>
                {
                    data[EXTRA_KEY_OS] = new KeyValue(EXTRA_KEY_OS, installedOs);

                    if (manifestExtraPathMap.TryGetValue(appId, out var extraPath))
                        data.SaveToFileWithAtomicRename(extraPath);
                });
            }
        }
    }

    /// <summary>
    /// Save the changes to the depot config for an app id
    /// </summary>
    /// <returns></returns>
    public void Save(uint appId)
    {
        manifestMap.TryGetValue(appId, out var manifest);
        manifestPathMap.TryGetValue(appId, out var path);
        manifestExtraMap.TryGetValue(appId, out var extraManifest);
        manifestExtraPathMap.TryGetValue(appId, out var extraPath);

        if (manifest == null && path != null && File.Exists(path))
        {
            try
            {
                File.Delete(path);
                if (extraPath != null)
                    File.Delete(extraPath);
            }
            catch (Exception) { }
        }
        else if (manifest != null && path != null && extraManifest != null && extraPath != null)
        {
            WithLock(() =>
            {
                var stateFlags = GetNormalizedStateFlags(appId);
                manifest[KEY_STATE_FLAGS] = new KeyValue(KEY_STATE_FLAGS, ((int)stateFlags).ToString());

                manifest.SaveToFileWithAtomicRename(path);
                extraManifest.SaveToFileWithAtomicRename(extraPath);
            });
        }
    }

    /// <summary>
    /// Returns the install directory for an app id
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public string? GetInstallDirectory(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return null;
        if (!manifestPathMap.TryGetValue(appId, out var manifestPath)) return null;

        return GetInstallDirectory(manifestPath, manifest);
    }

    /// <summary>
    /// Returns the install directory for an app
    /// </summary>
    /// <param name="data"></param>
    /// <returns></returns>
    public string? GetInstallDirectory(string manifestPath, KeyValue manifest)
    {
        return Path.Join(Directory.GetParent(manifestPath)?.FullName, "common", manifest[KEY_INSTALL_DIR].Value);
    }

    /// <summary>
    /// Returns the manifest ID installed related to the app id and depot id
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotId"></param>
    /// <returns></returns>
    public ulong? GetManifestID(uint appId, uint depotId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return null;

        var manifestId = manifest[KEY_INSTALLED_DEPOTS]?[depotId.ToString()]?[KEY_INSTALLED_DEPOTS_MANIFEST]?.AsUnsignedLong();
        return manifestId == 0 ? null : manifestId;
    }

    /// <summary>
    /// Get all depots for an app
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public List<(uint DepotId, ulong ManifestId, ulong ManifestSize)> GetDepots(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return [];

        var depots = new List<(uint, ulong, ulong)>();

        foreach (var child in manifest[KEY_INSTALLED_DEPOTS]?.Children ?? [])
        {
            if (!uint.TryParse(child.Name, out var depotId)) continue;

            var manifestId = child[KEY_INSTALLED_DEPOTS_MANIFEST]?.AsUnsignedLong();
            if (manifestId == null) continue;

            var manifestSize = child[KEY_INSTALLED_DEPOTS_SIZE]?.AsUnsignedLong();
            if (manifestSize == null) continue;

            depots.Add((depotId, (ulong)manifestId, (ulong)manifestSize));
        }

        return depots;
    }

    /// <summary>
    /// Get all shared depot ids for an app
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public List<uint> GetSharedDepotIds(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return [];
        return (manifest[KEY_SHARED_DEPOTS]?.Children ?? []).Where((x) => !string.IsNullOrEmpty(x.Name)).Select((x) => uint.Parse(x.Name!)).ToList();
    }

    /// <summary>
    /// Get all install scripts for an app
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public List<(uint DepotId, string Path)> GetInstallScripts(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return [];
        return manifest[KEY_INSTALL_SCRIPTS].Children
            .Where(x => uint.TryParse(x.Name, out _))
            .Select(x => (uint.Parse(x.Name!), x.AsString()!))
            .ToList();
    }

    /// <summary>
    /// Get all shared depots for an app
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public List<(uint DepotId, uint DepotAppId)> GetSharedDepots(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return [];
        return (manifest[KEY_SHARED_DEPOTS]?.Children ?? []).Select((x) => (uint.Parse(x.Name!), x.AsUnsignedInteger())).ToList();
    }


    /// <summary>
    /// Get all shared depot app ids for an app
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public List<uint> GetSharedDepotAppIds(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return [];
        return (manifest[KEY_SHARED_DEPOTS]?.Children ?? []).Select((x) => x.AsUnsignedInteger()).Where((x) => x != 0).ToList();
    }

    /// <summary>
    /// Gets the size in bytes downloaded by an app id
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public uint? GetSizeDownloaded(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return null;

        return manifest[KEY_BYTES_DOWNLOADED]?.AsUnsignedInteger();
    }

    /// <summary>
    /// Gets the download stage by an app id
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public DownloadStage? GetDownloadStage(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return null;

        var stateFlags = manifest[KEY_STATE_FLAGS]?.AsUnsignedInteger();

        if ((stateFlags & (int)StateFlags.Downloading) != 0
            || (stateFlags & (int)StateFlags.Staging) != 0
            || (stateFlags & (int)StateFlags.UpdateStarted) != 0
            || (stateFlags & (int)StateFlags.UpdateRunning) != 0
            || (stateFlags & (int)StateFlags.Committing) != 0
            || (stateFlags & (int)StateFlags.Staging) != 0)
        {
            return DownloadStage.Downloading;
        }

        if ((stateFlags & (int)StateFlags.Validating) != 0)
        {
            return DownloadStage.Verifying;
        }

        return DownloadStage.Preallocating;
    }

    /// <summary>
    /// Is app downloaded
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public bool IsAppDownloaded(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return false;

        var stateFlags = manifest[KEY_STATE_FLAGS]?.AsUnsignedInteger() ?? 0;
        return (stateFlags & (int)StateFlags.FullyInstalled) != 0;
    }

    /// <summary>
    /// Removes a depot ID installed for an app id
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotId"></param>
    public void RemoveDepot(uint appId, uint depotId)
    {
        if (!manifestMap.TryGetValue(appId, out var manifest)) return;

        WithLock(() =>
        {
            Console.WriteLine($"Removing depotId:{depotId} from appId:{appId}");

            var depotIdKey = depotId.ToString();
            var depots = manifest[KEY_INSTALLED_DEPOTS];
            var child = depots?.Children.Find((child) => child.Name == depotIdKey);
            if (child != null)
                depots!.Children.Remove(child);

            foreach (var entry in manifest[KEY_SHARED_DEPOTS].Children)
            {
                if (entry.Name == depotIdKey)
                {
                    manifest[KEY_SHARED_DEPOTS].Children.Remove(entry);
                    break;
                }
            }
        });
    }

    /// <summary>
    /// Set install script for depot
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotId"></param>
    /// <param name="path"></param>
    public void SetInstallScript(uint appId, uint depotId, string path)
    {
        if (manifestMap.TryGetValue(appId, out var manifest))
        {
            WithLock(() =>
            {
                var key = depotId.ToString();
                if (manifest[KEY_INSTALL_SCRIPTS] == KeyValue.Invalid)
                    manifest[KEY_INSTALL_SCRIPTS] = new KeyValue(key);

                manifest[KEY_INSTALL_SCRIPTS][key] = new KeyValue(key, path);
            });
        }
    }

    /// <summary>
    /// Clear install script for depot id
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotId"></param>
    public void RemoveInstallScript(uint appId, uint depotId)
    {
        if (manifestMap.TryGetValue(appId, out var manifest))
        {
            WithLock(() =>
            {
                var key = depotId.ToString();
                var child = manifest[KEY_INSTALL_SCRIPTS].Children.FirstOrDefault((child) => child.Name == key);
                if (child != null) manifest[KEY_INSTALL_SCRIPTS].Children.Remove(child);
            });
        }
    }

    /// <summary>
    /// Sets the manifest ID for an app id and depot id
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotId"></param>
    /// <param name="manifestId"></param>
    /// <param name="manifestSize"></param>
    public void SetManifestID(uint appId, uint depotId, ulong manifestId, ulong manifestSize, uint? dlcAppId)
    {
        if (!manifestMap.TryGetValue(appId, out KeyValue? value)) return;

        WithLock(() =>
        {
            var key = depotId.ToString();
            if (value[KEY_INSTALLED_DEPOTS][key] == KeyValue.Invalid)
                value[KEY_INSTALLED_DEPOTS][key] = new KeyValue(key);
            value[KEY_INSTALLED_DEPOTS][key][KEY_INSTALLED_DEPOTS_MANIFEST] = new KeyValue(KEY_INSTALLED_DEPOTS_MANIFEST, manifestId.ToString());
            value[KEY_INSTALLED_DEPOTS][key][KEY_INSTALLED_DEPOTS_SIZE] = new KeyValue(KEY_INSTALLED_DEPOTS_SIZE, manifestSize.ToString());

            if (dlcAppId == null || dlcAppId == appId)
            {
                var child = value[KEY_INSTALLED_DEPOTS][key].Children.FirstOrDefault((x) => x.Name == KEY_INSTALLED_DEPOTS_DLC_APP_ID);
                if (child != null)
                    value[KEY_INSTALLED_DEPOTS][key].Children.Remove(child);
            }
            else
                value[KEY_INSTALLED_DEPOTS][key][KEY_INSTALLED_DEPOTS_DLC_APP_ID] = new KeyValue(KEY_INSTALLED_DEPOTS_DLC_APP_ID, dlcAppId.ToString());
        });
    }

    /// <summary>
    /// Sets the shared depot id
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="depotAppId"></param>
    /// <param name="depotId"></param>
    public void SetSharedDepot(uint appId, uint depotAppId, uint depotId)
    {
        if (!manifestMap.TryGetValue(appId, out KeyValue? value)) return;

        WithLock(() =>
        {
            if (value[KEY_SHARED_DEPOTS] == KeyValue.Invalid)
                value[KEY_SHARED_DEPOTS] = new KeyValue(KEY_SHARED_DEPOTS);

            var key = depotId.ToString();
            value[KEY_SHARED_DEPOTS][key] = new KeyValue(key, depotAppId.ToString());
        });
    }

    /// <summary>
    /// Sets the total download property of the manifest
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="size"></param>
    public void SetTotalSize(uint appId, ulong size)
    {
        if (!manifestMap.TryGetValue(appId, out KeyValue? value)) return;

        WithLock(() =>
        {
            value[KEY_BYTES_TO_DOWNLOAD] = new KeyValue(KEY_BYTES_TO_DOWNLOAD, size.ToString());
        });
    }

    /// <summary>
    /// Sets the downloaded property of the manifest
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="size"></param>
    public void SetCurrentSize(uint appId, ulong size)
    {
        if (!manifestMap.TryGetValue(appId, out KeyValue? value)) return;

        WithLock(() =>
        {
            value[KEY_BYTES_DOWNLOADED] = new KeyValue(KEY_BYTES_DOWNLOADED, size.ToString());
        });
    }

    /// <summary>
    /// Sets the download stage
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="stage"></param>
    public void SetDownloadStage(uint appId, DownloadStage? stage, ulong? sizeOnDisk = null)
    {
        if (!manifestMap.TryGetValue(appId, out KeyValue? value)) return;

        var currentStateFlags = value[KEY_STATE_FLAGS]?.AsUnsignedInteger() ?? 0;

        var stateFlags = StateFlags.FullyInstalled;
        if ((currentStateFlags & (int)StateFlags.UpdateRequired) != 0)
            stateFlags |= StateFlags.UpdateRequired;

        // Set download paused in case of app being mid download so steam client doesn't start any downloads
        if (stage != null)
            stateFlags |= StateFlags.UpdatePaused;

        switch (stage)
        {
            case DownloadStage.Preallocating:
                stateFlags |= StateFlags.Preallocating;
                break;
            case DownloadStage.Downloading:
                stateFlags |= StateFlags.Downloading;
                break;
            case DownloadStage.Verifying:
                stateFlags |= StateFlags.Validating;
                break;
        }

        WithLock(() =>
        {
            if (stage == null)
            {
                value[KEY_LAST_UPDATED] = new KeyValue(KEY_LAST_UPDATED, DateTimeOffset.Now.ToUnixTimeSeconds().ToString());
                stateFlags &= ~StateFlags.UpdateRequired;
            }

            value[KEY_STATE_FLAGS] = new KeyValue(KEY_STATE_FLAGS, ((int)stateFlags).ToString());
        });

        if (sizeOnDisk != null)
            UpdateAppSizeOnDisk(appId, (ulong)sizeOnDisk);
    }

    /// <summary>
    /// Updates the app size on disk
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="sizeOnDisk"></param>
    /// <returns></returns>
    public void UpdateAppSizeOnDisk(uint appId, ulong sizeOnDisk)
    {
        var installDirectory = GetInstallDirectory(appId);
        if (installDirectory == null) return;

        WithLock(() =>
        {
            manifestMap[appId][KEY_SIZE_ON_DISK] = new KeyValue(KEY_SIZE_ON_DISK, sizeOnDisk.ToString());
        });
    }

    /// <summary>
    /// Sets the version/branch and removes the updatepending
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="version"></param>
    /// <param name="branch"></param>
    /// <param name="language"></param>
    /// <param name="os"></param>
    /// <param name="disabledDlc"></param>
    /// <param name="lastOwnedSteamId"></param>
    public void SetNewVersion(uint appId, uint version, string branch, string language, string os, string[] disabledDlc, string? lastOwnedSteamId = null)
    {
        if (!manifestMap.ContainsKey(appId)) return;

        WithLock(() =>
        {
            // TODO: Consider separating MOUNTED_CONFIG changes to when the download completes
            // USER_CONFIG should be a place for "staged" changes 
            string disabledDlcStr = String.Join(',', disabledDlc);
            manifestMap[appId][KEY_UNIVERSE] = new KeyValue(KEY_UNIVERSE, ((int)SteamClientApp.UNIVERSE).ToString());
            manifestMap[appId][KEY_BUILD_ID] = new KeyValue(KEY_BUILD_ID, version.ToString());
            manifestMap[appId][KEY_TARGET_BUILD_ID] = new KeyValue(KEY_TARGET_BUILD_ID, version.ToString());

            if (manifestMap[appId][KEY_USER_CONFIG] == KeyValue.Invalid)
                manifestMap[appId][KEY_USER_CONFIG] = new KeyValue(KEY_USER_CONFIG);
            manifestMap[appId][KEY_USER_CONFIG][KEY_CONFIG_LANGUAGE] = new KeyValue(KEY_CONFIG_LANGUAGE, language);

            if (manifestMap[appId][KEY_MOUNTED_CONFIG] == KeyValue.Invalid)
                manifestMap[appId][KEY_MOUNTED_CONFIG] = new KeyValue(KEY_MOUNTED_CONFIG);
            manifestMap[appId][KEY_MOUNTED_CONFIG][KEY_CONFIG_LANGUAGE] = new KeyValue(KEY_CONFIG_LANGUAGE, language);

            if (lastOwnedSteamId != null)
                manifestMap[appId][KEY_LAST_OWNER] = new KeyValue(KEY_LAST_OWNER, lastOwnedSteamId);

            if (!string.IsNullOrEmpty(branch) && branch != AppDownloadOptions.DEFAULT_BRANCH)
            {
                manifestMap[appId][KEY_MOUNTED_CONFIG][KEY_CONFIG_BETA_KEY] = new KeyValue(KEY_CONFIG_BETA_KEY, branch);
                manifestMap[appId][KEY_USER_CONFIG][KEY_CONFIG_BETA_KEY] = new KeyValue(KEY_CONFIG_BETA_KEY, branch);
            }
            else
            {
                var mountedChild = manifestMap[appId][KEY_MOUNTED_CONFIG]?.Children.FirstOrDefault((child) => child.Name == KEY_CONFIG_BETA_KEY);
                if (mountedChild != null) manifestMap[appId][KEY_MOUNTED_CONFIG].Children.Remove(mountedChild);

                var userConfigChild = manifestMap[appId][KEY_USER_CONFIG]?.Children.FirstOrDefault((child) => child.Name == KEY_CONFIG_BETA_KEY);
                if (userConfigChild != null) manifestMap[appId][KEY_USER_CONFIG].Children.Remove(userConfigChild);
            }

            if (!string.IsNullOrEmpty(disabledDlcStr))
            {
                manifestMap[appId][KEY_USER_CONFIG][KEY_CONFIG_DISABLED_DLC] = new KeyValue(KEY_CONFIG_DISABLED_DLC, disabledDlcStr);
                manifestMap[appId][KEY_MOUNTED_CONFIG][KEY_CONFIG_DISABLED_DLC] = new KeyValue(KEY_CONFIG_DISABLED_DLC, disabledDlcStr);
            }
            else
            {
                var userConfigChild = manifestMap[appId][KEY_USER_CONFIG]?.Children.FirstOrDefault((child) => child.Name == KEY_CONFIG_BETA_KEY);
                var mountedChild = manifestMap[appId][KEY_MOUNTED_CONFIG]?.Children.FirstOrDefault((child) => child.Name == KEY_CONFIG_BETA_KEY);

                if (mountedChild != null) manifestMap[appId][KEY_MOUNTED_CONFIG].Children.Remove(mountedChild);
                if (userConfigChild != null) manifestMap[appId][KEY_USER_CONFIG].Children.Remove(userConfigChild);
            }

            manifestExtraMap[appId][EXTRA_KEY_OS] = new KeyValue(EXTRA_KEY_OS, os);
        });
    }

    /// <summary>
    /// Sets the updatepending
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="latestVersion"></param>
    public void SetUpdatePending(uint appId, string latestVersion)
    {
        if (!manifestMap.ContainsKey(appId)) return;

        WithLock(() =>
        {
            var currentStateFlags = manifestMap[appId][KEY_STATE_FLAGS]?.AsUnsignedInteger() ?? 0;
            manifestMap[appId][KEY_STATE_FLAGS] = new KeyValue(KEY_STATE_FLAGS, (currentStateFlags | (int)StateFlags.UpdateRequired).ToString());
            manifestExtraMap[appId][EXTRA_KEY_LATEST_BUILD_ID] = new KeyValue(EXTRA_KEY_LATEST_BUILD_ID, latestVersion);
        });
    }

    /// <summary>
    /// Sets the app as not update pending
    /// </summary>
    /// <param name="appId"></param>
    public void SetNotUpdatePending(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var value)) return;

        WithLock(() =>
        {
            value[KEY_STATE_FLAGS] = new KeyValue(KEY_STATE_FLAGS, ((int)StateFlags.FullyInstalled).ToString());
        });
    }

    /// <summary>
    /// Ensures the necessary entry exists in the manifest map
    /// </summary>
    /// <param name="installDirectory"></param>
    /// <param name="appId"></param>
    /// <param name="name"></param>
    public void EnsureEntryExists(string installDirectory, uint appId, string name)
    {
        if (manifestPathMap.ContainsKey(appId)) return;

        WithLock(() =>
        {
            manifestPathMap.Remove(appId, out var _);
            manifestMap.Remove(appId, out var _);

            var steamappsFolder = Directory.GetParent(Directory.GetParent(installDirectory)!.FullName)!.FullName;
            var manifestPath = Path.Join(steamappsFolder, $"appmanifest_{appId}.acf");
            var manifestExtraPath = manifestPath.Replace(".acf", ".extra.acf");

            if (!manifestPathMap.ContainsKey(appId))
                manifestPathMap.TryAdd(appId, manifestPath);
            else
                manifestPathMap[appId] = manifestPath;

            if (!manifestMap.ContainsKey(appId))
            {
                manifestMap.TryAdd(appId, new KeyValue(KEY_APP_STATE));
                manifestMap[appId][KEY_APP_ID] = new KeyValue(KEY_APP_ID, appId.ToString());
            }

            if (manifestMap[appId][KEY_INSTALLED_DEPOTS] == KeyValue.Invalid)
                manifestMap[appId][KEY_INSTALLED_DEPOTS] = new KeyValue(KEY_INSTALLED_DEPOTS);

            manifestMap[appId][KEY_NAME] = new KeyValue(KEY_NAME, name);
            manifestMap[appId][KEY_INSTALL_DIR] = new KeyValue(KEY_INSTALL_DIR, Path.GetFileName(installDirectory));
            manifestMap[appId][KEY_AUTO_UPDATE_BEHAVIOR] = new KeyValue(KEY_AUTO_UPDATE_BEHAVIOR, "1");
            manifestMap[appId][KEY_ALLOW_OTHER_DOWNLOADS_WHILE_RUNNING] = new KeyValue(KEY_ALLOW_OTHER_DOWNLOADS_WHILE_RUNNING, "0");
            manifestMap[appId][KEY_SCHEDULED_AUTO_UPDATE] = new KeyValue(KEY_SCHEDULED_AUTO_UPDATE, "0");
            manifestMap[appId][KEY_FULL_VALIDATE_AFTER_NEXT_UPDATE] = new KeyValue(KEY_FULL_VALIDATE_AFTER_NEXT_UPDATE, "0");

            // Extra
            if (!manifestExtraMap.ContainsKey(appId))
            {
                manifestExtraMap.TryAdd(appId, new KeyValue(KEY_APP_STATE));
                manifestExtraMap[appId][KEY_APP_ID] = new KeyValue(KEY_APP_ID, appId.ToString());
            }

            if (!manifestExtraPathMap.ContainsKey(appId))
                manifestExtraPathMap.TryAdd(appId, manifestExtraPath);
            else
                manifestExtraPathMap[appId] = manifestExtraPath;
        });
    }

    /// <summary>
    /// List of installed app options
    /// </summary>
    /// <returns></returns>
    public InstallOptionsExtended[] GetInstalledAppOptions()
    {
        var manifests = manifestMap.Where((entry) => manifestPathMap.ContainsKey(entry.Key));
        var infos = new List<InstallOptionsExtended>();

        foreach (var entry in manifests)
        {
            var installedApp = GetInstalledAppOptions(entry.Key);
            if (installedApp == null) continue;
            infos.Add(installedApp);
        }

        return [.. infos];
    }

    /// <summary>
    /// List of installed app options
    /// </summary>
    /// <returns></returns>
    public InstallOptionsExtended? GetInstalledAppOptions(uint appId)
    {
        var installDir = GetInstallDirectory(appId);
        if (installDir == null) return null;
        if (!manifestMap.TryGetValue(appId, out var data)) return null;

        var os = GetOS(appId);

        var branch = GetBranch(appId);
        var depots = GetDepots(appId);

        return new InstallOptionsExtended
        {
            appId = appId,
            installDir = installDir,
            branch = branch,
            language = Locale.SteamCodeToLocale(data[KEY_USER_CONFIG][KEY_CONFIG_LANGUAGE]?.AsString()) ?? "en-US",
            version = data[KEY_BUILD_ID].AsString() ?? "",
            os = os,
            architecture = "",
            depotIds = depots.Select(x => (x.DepotId, x.ManifestId)).ToArray(),
            isUpdatePending = (data[KEY_STATE_FLAGS].AsUnsignedInteger() & (int)StateFlags.UpdateRequired) != 0,
        };
    }

    /// <summary>
    /// Verifies all the installed apps have a size, and if not, get their sizes
    /// </summary>
    /// <returns></returns>
    public async Task<bool> VerifyAppsAreSized()
    {
        var manifests = manifestMap.Where((entry) => manifestPathMap.ContainsKey(entry.Key));
        var appSizesToUpdate = new List<(uint, ulong, string)>();

        foreach (var entry in manifests)
        {
            if (!manifestExtraMap.TryGetValue(entry.Key, out var manifestExtra)) continue;

            var appId = entry.Key;
            var totalDownloadSize = entry.Value[KEY_BYTES_TO_DOWNLOAD].AsUnsignedLong();
            var diskSize = entry.Value[KEY_SIZE_ON_DISK].AsUnsignedLong();

            if (steamSession != null && diskSize == 0 && totalDownloadSize == 0)
            {
                var os = GetOS(appId);
                var installPath = GetInstallDirectory(entry.Key)!;
                var disabledDlc = (entry.Value[KEY_USER_CONFIG]?[KEY_CONFIG_DISABLED_DLC]?.AsString() ?? "").Split(',');
                var branch = entry.Value[KEY_MOUNTED_CONFIG]?[KEY_CONFIG_BETA_KEY]?.AsString() ?? AppDownloadOptions.DEFAULT_BRANCH;
                var language = entry.Value[KEY_MOUNTED_CONFIG]?[KEY_CONFIG_LANGUAGE]?.AsString();
                language = Locale.SteamCodeToLocale(language) ?? "en-US";
                var contentDownloader = new ContentDownloader(steamSession, this);
                var installOptions = new InstallOptions
                {
                    branch = branch,
                    language = language,
                    os = os,
                    disabled_dlc = disabledDlc
                };
                var options = new AppDownloadOptions(installOptions, installPath);
                totalDownloadSize = await contentDownloader.GetTotalDownloadSizeAsync(appId, options);

                if (totalDownloadSize != 0)
                    appSizesToUpdate.Add((appId, totalDownloadSize, installPath));
            }
        }

        if (appSizesToUpdate.Count > 0)
        {
            foreach (var (appId, size, installPath) in appSizesToUpdate)
            {
                Console.WriteLine($"Updating total sizes which wasn't found for appId:{appId}, size:{size}");
                SetTotalSize(appId, size);
                UpdateAppSizeOnDisk(appId, await Disk.GetFolderSizeWithDu(installPath));
                Save(appId);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// List of installed apps with their install information
    /// </summary>
    /// <returns></returns>
    public InstalledAppDescription[] GetInstalledAppInfo()
    {
        var manifests = manifestMap.Where((entry) => manifestPathMap.ContainsKey(entry.Key));
        var infos = new List<InstalledAppDescription>();

        foreach (var entry in manifests)
        {
            if (!manifestExtraMap.TryGetValue(entry.Key, out var manifestExtra)) continue;

            var appId = entry.Key;
            var os = GetOS(appId);

            infos.Add(new InstalledAppDescription
            {
                AppId = appId.ToString(),
                InstalledPath = GetInstallDirectory(entry.Key)!,
                DownloadedBytes = entry.Value[KEY_BYTES_DOWNLOADED].AsUnsignedLong(),
                TotalDownloadSize = entry.Value[KEY_BYTES_TO_DOWNLOAD].AsUnsignedLong(),
                DiskSize = entry.Value[KEY_SIZE_ON_DISK].AsUnsignedLong(),
                Version = entry.Value[KEY_BUILD_ID].AsString() ?? "",
                LatestVersion = manifestExtra[EXTRA_KEY_LATEST_BUILD_ID].AsString() ?? "",
                UpdatePending = (entry.Value[KEY_STATE_FLAGS].AsUnsignedInteger() & (int)StateFlags.UpdateRequired) != 0,
                Os = os,
                Language = entry.Value[KEY_USER_CONFIG]?[KEY_CONFIG_LANGUAGE]?.AsString() ?? "",
                DisabledDlc = (entry.Value[KEY_USER_CONFIG]?[KEY_CONFIG_DISABLED_DLC]?.AsString() ?? "").Split(',')
            });
        }

        return [.. infos];
    }

    /// <summary>
    /// Installed apps with its install information
    /// </summary>
    /// <returns></returns>
    public (InstalledAppDescription Info, string Branch)? GetInstalledAppInfo(uint appId)
    {
        manifestMap.TryGetValue(appId, out var manifest);
        var installDirectory = GetInstallDirectory(appId);
        if (manifest == null || installDirectory == null) return null;
        if (!manifestExtraMap.TryGetValue(appId, out var manifestExtra)) return null;

        var branch = manifest[KEY_MOUNTED_CONFIG]?[KEY_CONFIG_BETA_KEY]?.AsString() ?? AppDownloadOptions.DEFAULT_BRANCH;
        var os = GetOS(appId);

        return (new InstalledAppDescription
        {
            AppId = appId.ToString(),
            InstalledPath = installDirectory,
            DownloadedBytes = manifest[KEY_BYTES_DOWNLOADED].AsUnsignedLong(),
            TotalDownloadSize = manifest[KEY_BYTES_TO_DOWNLOAD].AsUnsignedLong(),
            Version = manifest[KEY_BUILD_ID].AsString() ?? "",
            LatestVersion = manifestExtra[EXTRA_KEY_LATEST_BUILD_ID].AsString() ?? "",
            UpdatePending = (manifest[KEY_STATE_FLAGS].AsUnsignedInteger() & (int)StateFlags.UpdateRequired) != 0,
            Os = os,
            Language = manifest[KEY_USER_CONFIG]?[KEY_CONFIG_LANGUAGE]?.AsString() ?? "",
            DisabledDlc = (manifest[KEY_USER_CONFIG]?[KEY_CONFIG_DISABLED_DLC]?.AsString() ?? "").Split(',')
        }, branch);
    }

    /// <summary>
    /// Get map of app id to version/branch
    /// </summary>
    /// <returns></returns>
    public Dictionary<string, (string version, string branch)> GetAppIdToVersionBranchMap(bool ignoreUpdatePending = false)
    {
        var map = new Dictionary<string, (string version, string branch)>();

        foreach (var entry in manifestMap)
        {
            var version = entry.Value[KEY_BUILD_ID]?.AsString();
            var needsUpdate = (entry.Value[KEY_STATE_FLAGS].AsUnsignedInteger() & (int)StateFlags.UpdateRequired) != 0;
            var branch = entry.Value[KEY_MOUNTED_CONFIG]?[KEY_CONFIG_BETA_KEY]?.AsString() ?? AppDownloadOptions.DEFAULT_BRANCH;

            if (version != null && branch != null && (!ignoreUpdatePending || !needsUpdate))
                map.Add(entry.Key.ToString(), (version, branch));
        }

        return map;
    }

    /// <summary>
    /// Gets the branch associated to an appId
    /// </summary>
    /// <param name="appId"></param>
    /// <returns></returns>
    public string GetBranch(uint appId)
    {
        return manifestMap[appId]?[KEY_MOUNTED_CONFIG]?[KEY_CONFIG_BETA_KEY]?.AsString() ?? AppDownloadOptions.DEFAULT_BRANCH;
    }

    /// <summary>
    /// Removes the information related to the installed app id
    /// </summary>
    /// <param name="appId"></param>
    public void RemoveInstalledApp(uint appId)
    {
        var installDirectory = GetInstallDirectory(appId);

        if (installDirectory != null)
        {
            if (Directory.Exists(installDirectory))
                Directory.Delete(installDirectory, true);

            if (manifestPathMap.TryGetValue(appId, out var manifestPath) && File.Exists(manifestPath))
                File.Delete(manifestPath);

            if (manifestExtraPathMap.TryGetValue(appId, out var manifestExtraPath) && File.Exists(manifestExtraPath))
                File.Delete(manifestExtraPath);

            WithLock(() =>
            {
                manifestPathMap.Remove(appId, out var _);
                manifestMap.Remove(appId, out var _);
            });
        }
    }

    /// <summary>
    /// Moves the installed app to a new directory. The old copy stays as it is until the new one is complete,
    /// on its drive and has the only manifest; from then on nothing touches the new copy.
    /// </summary>
    /// <param name="appId"></param>
    /// <param name="newInstallDirectory"></param>
    /// <param name="OnMoveItemProgressed"></param>
    /// <param name="OnMoveItemCompleted"></param>
    /// <param name="OnMoveItemFailed"></param>
    /// <param name="ct"></param>
    public void MoveInstalledApp(
        uint appId,
        string newInstallDirectory,
        Action<(string appId, double progress)>? OnMoveItemProgressed,
        Action<(string appId, string installFolder)>? OnMoveItemCompleted,
        Action<(string appId, string error)>? OnMoveItemFailed)
    {
        var cts = new CancellationTokenSource();
        if (!_moveCancellationTokenMap.TryAdd(appId, cts))
        {
            Console.Error.WriteLine($"Move already in progress for app:{appId}");
            OnMoveItemFailed?.Invoke((appId.ToString(), DbusErrors.DownloadInProgress));
            return;
        }

        newInstallDirectory = Path.TrimEndingDirectorySeparator(newInstallDirectory);
        AppMove? move = null;

        try
        {
            if (!manifestPathMap.ContainsKey(appId) || !manifestExtraPathMap.ContainsKey(appId))
                throw DbusExceptionHelper.ThrowAppNotInstalled();

            var currentInstallDirectory = GetInstallDirectory(appId);
            if (currentInstallDirectory == null) throw DbusExceptionHelper.ThrowAppNotInstalled();

            // Both paths can lead to the same folder, through a link for example
            var currentFolder = ClientSharedMemory.Stat(currentInstallDirectory, follow: true);
            if (currentFolder != null && currentFolder?.Id == ClientSharedMemory.Stat(newInstallDirectory, follow: true)?.Id)
            {
                Console.WriteLine($"App:{appId} is already in {newInstallDirectory}");
                OnMoveItemCompleted?.Invoke((appId.ToString(), newInstallDirectory));
                return;
            }

            ThrowIfUsedByAnotherApp(newInstallDirectory, appId);
            HandleLeftovers(newInstallDirectory);
            ThrowIfNotThisApp(newInstallDirectory, currentInstallDirectory, appId);

            move = new AppMove(appId, currentInstallDirectory, newInstallDirectory, cts.Token);
            CopyApp(move, (progress) => OnMoveItemProgressed?.Invoke((appId.ToString(), progress)));
            CheckCopy(move);

            string? replacedDirectory = null;
            WithLock(() => replacedDirectory = SwitchToCopy(move));

            RemoveOldDirectory(move);
            if (replacedDirectory != null)
                RemoveReplacedDirectory(move, replacedDirectory);

            OnMoveItemProgressed?.Invoke((appId.ToString(), 100));
            OnMoveItemCompleted?.Invoke((appId.ToString(), newInstallDirectory));
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Operation cancelled, rolling back...");
            RemoveCopy(move);
            OnMoveItemFailed?.Invoke((appId.ToString(), DbusErrors.MoveItemCancelled));
        }
        catch (DBusException err)
        {
            Console.Error.WriteLine($"DBus exception when moving item: {err}");
            RemoveCopy(move);
            OnMoveItemFailed?.Invoke((appId.ToString(), err.ErrorName));
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Exception when moving item: {err}");
            RemoveCopy(move);
            var isFull = err.Message.Contains("No space left on device");
            OnMoveItemFailed?.Invoke((appId.ToString(), isFull ? DbusErrors.NotEnoughSpace : err.Message));
        }
        finally
        {
            _moveCancellationTokenMap.TryRemove(appId, out var _);
        }
    }

    private sealed record AppMove(uint AppId, string OldDirectory, string NewDirectory, CancellationToken Token)
    {
        // Beside the new directory. Apps can share a directory name, so the id is in it
        public string CopyDirectory { get; } = GetMoveDirectory(NewDirectory, $"new-{AppId}");

        // The original files, as they were when they were copied
        public Dictionary<string, FileState> Copied { get; } = [];
    }

    private readonly record struct FileState(long Size, DateTime WriteTime);

    /// <summary>
    /// Copies the app beside its new directory. What an earlier move left there is not trusted: after a power cut a
    /// file can have the right size and time, and nothing in it
    /// </summary>
    private static void CopyApp(AppMove move, Action<double> onProgress)
    {
        if (Directory.Exists(move.CopyDirectory))
            Directory.Delete(move.CopyDirectory, true);
        Directory.CreateDirectory(move.CopyDirectory);

        var (directories, files) = ListInstallDirectory(move.OldDirectory, move.Token);
        foreach (var directory in directories)
        {
            move.Token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(move.CopyDirectory, directory));
        }

        int processedItems = 0;
        foreach (var file in files)
        {
            move.Token.ThrowIfCancellationRequested();

            var source = Path.Combine(move.OldDirectory, file);
            move.Copied[file] = GetFileState(source);
            File.Copy(source, Path.Combine(move.CopyDirectory, file));

            processedItems++;
            onProgress((int)((double)processedItems / files.Count * 100));
        }
    }

    /// <summary>
    /// Throws unless the drive has the whole copy and the app is still what was copied
    /// </summary>
    private static void CheckCopy(AppMove move)
    {
        Disk.Flush(move.CopyDirectory);

        foreach (var file in ListInstallDirectory(move.OldDirectory, move.Token).Files)
        {
            if (!move.Copied.TryGetValue(file, out var state) || GetFileState(Path.Combine(move.OldDirectory, file)) != state)
                throw new IOException($"{file} was changed during the move");
            if (GetFileState(Path.Combine(move.CopyDirectory, file)).Size != state.Size)
                throw new IOException($"The copy of {file} is not complete");
        }
    }

    /// <summary>
    /// Makes the copy the app, or throws and leaves everything as it was. Needs the lock, also for what it undoes.
    /// Returns the directory that was in the way, under its new name
    /// </summary>
    private string? SwitchToCopy(AppMove move)
    {
        var (appId, newDirectory) = (move.AppId, move.NewDirectory);
        var newLibraryDirectory = GetLibraryDirectory(newDirectory);
        var newManifestPath = Path.Join(newLibraryDirectory, $"appmanifest_{appId}.acf");
        var newExtraManifestPath = newManifestPath.Replace(".acf", ".extra.acf");
        var oldManifestPath = manifestPathMap[appId];
        var oldExtraManifestPath = manifestExtraPathMap[appId];
        string? replacedDirectory = null;

        move.Token.ThrowIfCancellationRequested();
        // Either could have come while this app was copied
        ThrowIfUsedByAnotherApp(newDirectory, appId);
        ThrowIfNotThisApp(newDirectory, move.OldDirectory, appId);

        var undo = new Stack<Action>();
        try
        {
            if (Directory.Exists(newDirectory))
            {
                replacedDirectory = SetAside(newDirectory, REPLACED_DIRECTORY);
                undo.Push(() => Directory.Move(replacedDirectory, newDirectory));
            }
            Directory.Move(move.CopyDirectory, newDirectory);
            undo.Push(() => Directory.Move(newDirectory, move.CopyDirectory));

            foreach (var path in new[] { newManifestPath, newExtraManifestPath })
            {
                var replaced = File.Exists(path) ? File.ReadAllBytes(path) : null;
                undo.Push(() =>
                {
                    if (replaced == null) File.Delete(path);
                    else File.WriteAllBytes(path, replaced);
                });
            }
            manifestMap[appId].SaveToFileWithAtomicRename(newManifestPath);
            manifestExtraMap[appId].SaveToFileWithAtomicRename(newExtraManifestPath);

            // "common" can be on another drive than the manifests
            Disk.Flush(Directory.GetParent(newDirectory)!.FullName);
            Disk.Flush(newLibraryDirectory);

            // The switch: from here on the new copy is the app, and nothing undoes it
            File.Delete(oldManifestPath);
        }
        catch
        {
            UndoSwitch(undo);
            throw;
        }

        manifestPathMap[appId] = newManifestPath;
        manifestExtraPathMap[appId] = newExtraManifestPath;
        try
        {
            File.Delete(oldExtraManifestPath);
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Could not remove {oldExtraManifestPath}: {err}");
        }
        return replacedDirectory;
    }

    private static void UndoSwitch(Stack<Action> undo)
    {
        while (undo.TryPop(out var step))
        {
            try
            {
                step();
            }
            catch (Exception err)
            {
                Console.Error.WriteLine($"Could not undo all of a failed move: {err}");
            }
        }
    }

    /// <summary>
    /// Removes the old directory of an app that has moved. If something in it can't be brought over, or another app
    /// uses it, it stays
    /// </summary>
    private void RemoveOldDirectory(AppMove move)
    {
        var directory = move.OldDirectory;
        try
        {
            var libraryDirectory = GetLibraryDirectory(directory);
            WithLock(() =>
            {
                ThrowIfUsedByAnotherApp(directory, move.AppId);
                // Under its new name nobody writes to it anymore
                directory = SetAside(directory, OLD_DIRECTORY);
            });

            var late = FindFiles(directory, (file) => !IsAsCopied(file) || !IsInNewDirectory(file));
            foreach (var file in late)
                CopyLateFile(Path.Combine(directory, file), Path.Combine(move.NewDirectory, file));

            // Without this a power cut could bring the old manifest back, but not the files
            Disk.Flush(libraryDirectory);
            if (late.Count > 0)
                Disk.Flush(move.NewDirectory);

            if (FindFiles(directory, (file) => !IsInNewDirectory(file)).FirstOrDefault() is { } missing)
                throw new IOException($"The moved app does not have its {missing}");
            Directory.Delete(directory, true);
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"App:{move.AppId} was moved, but {directory} stays: {err}");
        }

        bool IsAsCopied(string file) =>
            move.Copied.TryGetValue(file, out var state) && GetFileState(Path.Combine(directory, file)) == state;

        bool IsInNewDirectory(string file) => HasSameFile(directory, move.NewDirectory, file);
    }

    // Some drives store write times in steps of two seconds
    private static bool HasSameFile(string directory, string otherDirectory, string file)
    {
        var path = Path.Combine(otherDirectory, file);
        if (!File.Exists(path)) return false;
        var (state, otherState) = (GetFileState(Path.Combine(directory, file)), GetFileState(path));
        return state.Size == otherState.Size && (state.WriteTime - otherState.WriteTime).Duration() <= TimeSpan.FromSeconds(2);
    }

    /// <summary>
    /// Brings a file over that was written to the old directory after the copy was checked, unless the new one is newer
    /// </summary>
    private static void CopyLateFile(string source, string destination)
    {
        var state = GetFileState(source);
        if (File.Exists(destination) && GetFileState(destination).WriteTime > state.WriteTime) return;

        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temporaryFile = $"{destination}{MOVE_PREFIX}late";
        try
        {
            File.Copy(source, temporaryFile, true);
            Disk.Flush(directory);
            if (GetFileState(source) != state)
                throw new IOException($"{source} is still being written");
            File.Move(temporaryFile, destination, true);
        }
        catch
        {
            File.Delete(temporaryFile);
            throw;
        }
        Console.WriteLine($"Brought over {source}, it was written during the move");
    }

    /// <summary>
    /// Removes what was at the new directory before. If something in it is not in the app, it stays, under a name that
    /// a person finds
    /// </summary>
    private static void RemoveReplacedDirectory(AppMove move, string directory)
    {
        try
        {
            if (FindMissing(directory, move.NewDirectory) is { } missing)
                throw new IOException($"The moved app does not have the same {missing}");
            Directory.Delete(directory, true);
        }
        catch (Exception err)
        {
            var kept = ShowKept(directory, move.NewDirectory);
            Console.Error.WriteLine($"App:{move.AppId} was moved. What was in {move.NewDirectory} stays as {kept}: {err}");
        }
    }

    private static string ShowKept(string directory, string newDirectory)
    {
        for (var number = 1; number < 10; number++)
        {
            var kept = $"{newDirectory}{(number == 1 ? "" : $" {number}")} (before the move)";
            if (Path.Exists(kept)) continue;
            try
            {
                Directory.Move(directory, kept);
                return kept;
            }
            // The move is done, whatever stops the rename. EPERM, as for an immutable folder, is no IOException
            catch (Exception err)
            {
                Console.Error.WriteLine($"Could not rename {directory} to {kept}: {err.Message}");
                break;
            }
        }
        return directory;
    }

    /// <summary>
    /// The first file or directory that another directory does not have too
    /// </summary>
    private static string? FindMissing(string directory, string otherDirectory)
    {
        var (directories, files) = ListInstallDirectory(directory, CancellationToken.None);
        return files.Find((file) => !HasSameFile(directory, otherDirectory, file))
            ?? directories.Find((child) => !Directory.Exists(Path.Combine(otherDirectory, child)));
    }

    private static void RemoveCopy(AppMove? move)
    {
        try
        {
            if (move != null && Directory.Exists(move.CopyDirectory))
                Directory.Delete(move.CopyDirectory, true);
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Could not remove all of {move?.CopyDirectory}: {err}");
        }
    }

    /// <summary>
    /// If a crash came between the two renames of the switch, what was in the directory gets its name back. Logs what
    /// else earlier moves left of it
    /// </summary>
    private void HandleLeftovers(string installDirectory)
    {
        try
        {
            var directory = new DirectoryInfo(installDirectory);
            if (!directory.Parent!.Exists) return;

            var name = new Regex($"^{Regex.Escape(MOVE_PREFIX)}({OLD_DIRECTORY}|{REPLACED_DIRECTORY})-[0-9]+-{Regex.Escape(directory.Name)}$");
            var leftovers = directory.Parent.GetDirectories($"{MOVE_PREFIX}*").Where((leftover) => name.IsMatch(leftover.Name)).ToList();
            var replaced = leftovers.FindAll((leftover) => leftover.Name.StartsWith($"{MOVE_PREFIX}{REPLACED_DIRECTORY}-"));
            WithLock(() =>
            {
                if (replaced.Count != 1 || Directory.Exists(installDirectory)) return;
                Directory.Move(replaced[0].FullName, installDirectory);
                leftovers.Remove(replaced[0]);
                Console.WriteLine($"{replaced[0].FullName} is {installDirectory} again, a move was cut off");
            });

            foreach (var leftover in leftovers)
            {
                var size = FindFiles(leftover.FullName, (_) => true).Sum((file) => GetSize(Path.Combine(leftover.FullName, file)));
                Console.WriteLine($"An earlier move left {leftover.FullName}, {size} bytes");
            }
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Could not look at what earlier moves left of {installDirectory}: {err}");
        }

        // A broken link has no size
        static long GetSize(string path)
        {
            try
            {
                return GetFileState(path).Size;
            }
            catch (IOException)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Throws if another app is installed in a directory. Apps can have the same directory name
    /// </summary>
    private static void ThrowIfUsedByAnotherApp(string installDirectory, uint appId)
    {
        var library = GetLibraryDirectory(installDirectory);
        if (!Directory.Exists(library)) return;

        foreach (var path in Directory.EnumerateFiles(library, "appmanifest_*.acf"))
        {
            if (path.EndsWith(".extra.acf")) continue;
            var manifest = KeyValue.LoadFromString(File.ReadAllText(path));
            if (manifest == null || manifest["appid"].AsUnsignedInteger() == appId) continue;
            if (IsInstalledIn(manifest, installDirectory))
                throw new IOException($"{installDirectory} is used by another app, see {path}");
        }
    }

    /// <summary>
    /// Throws if a new directory can be the person's own. It is not if this app's manifest is in that library, or if
    /// the app has everything in it
    /// </summary>
    private static void ThrowIfNotThisApp(string newDirectory, string oldDirectory, uint appId)
    {
        if (!Directory.Exists(newDirectory)) return;

        var path = Path.Join(GetLibraryDirectory(newDirectory), $"appmanifest_{appId}.acf");
        var manifest = File.Exists(path) ? KeyValue.LoadFromString(File.ReadAllText(path)) : null;
        if (manifest != null && IsInstalledIn(manifest, newDirectory)) return;

        if (FindMissing(newDirectory, oldDirectory) != null)
            throw new IOException($"There is already another folder at {newDirectory}");
    }

    private static bool IsInstalledIn(KeyValue manifest, string installDirectory) =>
        string.Equals(manifest[KEY_INSTALL_DIR].Value, Path.GetFileName(installDirectory), StringComparison.OrdinalIgnoreCase);

    // Steam's layout is <library>/common/<app>
    private static string GetLibraryDirectory(string installDirectory) =>
        Directory.GetParent(installDirectory)!.Parent!.FullName;

    /// <summary>
    /// A directory beside an install directory that only a move uses. Steam finds apps by their manifests, so it is
    /// never taken for one
    /// </summary>
    private static string GetMoveDirectory(string installDirectory, string use) =>
        Path.Join(Path.GetDirectoryName(installDirectory), $"{MOVE_PREFIX}{use}-{Path.GetFileName(installDirectory)}");

    private static string SetAside(string installDirectory, string use)
    {
        var directory = GetMoveDirectory(installDirectory, $"{use}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        Directory.Move(installDirectory, directory);
        return directory;
    }

    private static List<string> FindFiles(string directory, Predicate<string> match) =>
        ListInstallDirectory(directory, CancellationToken.None).Files.FindAll(match);

    /// <summary>
    /// State of a file, or of the file a link leads to
    /// </summary>
    private static FileState GetFileState(string path)
    {
        var file = (FileInfo?)File.ResolveLinkTarget(path, true) ?? new FileInfo(path);
        return new FileState(file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// Lists the directories and files under a directory, relative to it. Links are followed, except one that leads
    /// back to a directory it is in: that would never end
    /// </summary>
    private static (List<string> Directories, List<string> Files) ListInstallDirectory(string root, CancellationToken ct)
    {
        var directories = new List<string>();
        var files = new List<string>();
        var above = new Stack<ClientSharedMemory.FileId?>();

        void List(string directory)
        {
            above.Push(ClientSharedMemory.Stat(directory, follow: true)?.Id);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                files.Add(Path.GetRelativePath(root, file));
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (above.Contains(ClientSharedMemory.Stat(child, follow: true)?.Id))
                {
                    Console.WriteLine($"Skipping {child}, it leads back to a directory it is in");
                    continue;
                }
                directories.Add(Path.GetRelativePath(root, child));
                List(child);
            }
            above.Pop();
        }

        List(root);
        return (directories, files);
    }

    public async Task CancelMoveInstalledApp(uint appId)
    {
        if (_moveCancellationTokenMap.TryGetValue(appId, out var cts))
            await cts.CancelAsync();
    }

    public List<uint> GetDisabledDlcIds(uint appId)
    {
        if (!manifestMap.TryGetValue(appId, out var data)) return [];
        return data[KEY_USER_CONFIG]?[KEY_CONFIG_DISABLED_DLC]?.AsString()?.Split(",").Select(uint.Parse).ToList() ?? [];
    }

    public async Task FininishDownloadAndSave(uint appId)
    {
        var installDir = GetInstallDirectory(appId);
        if (installDir == null) return;

        SetNotUpdatePending(appId);
        SetDownloadStage(appId, null);
        UpdateAppSizeOnDisk(appId, await Disk.GetFolderSizeWithDu(installDir));
        Save(appId);
    }

    private string GetOS(uint appId)
    {
        var globalConfig = new GlobalConfig(GlobalConfig.DefaultPath());
        var compatTool = globalConfig.GetCompatForApp(appId).ToLower();
        if (compatTool.Contains("proton") || compatTool.Contains("wine"))
            return "windows";

        var osFromDepot = TryGetOsFromDepots(appId);

        // Only consider the extra manifest data if the depots are empty
        if (osFromDepot == null && manifestExtraMap.TryGetValue(appId, out var extraData))
        {
            var installedOs = extraData[EXTRA_KEY_OS]?.AsString();
            if (!string.IsNullOrEmpty(installedOs)) return installedOs;
        }

        return osFromDepot ?? "";
    }

    private string? TryGetOsFromDepots(uint appId)
    {
        var depots = GetDepots(appId);
        if (depots.Count == 0) return null;

        var appInfo = appInfoCache.GetCached(appId);
        if (appInfo == null) return null;

        var depotsSection = appInfo["depots"];

        foreach (var (depotId, _, _) in depots)
        {
            var oslist = depotsSection[depotId.ToString()]["config"]["oslist"]?.AsString();

            if (!string.IsNullOrEmpty(oslist))
            {
                var oslistSplit = oslist.Split(",");

                if (oslistSplit.Count() == 1)
                    return oslistSplit.FirstOrDefault();
            }
        }

        var defaultOslist = appInfo["common"]["oslist"].AsString();
        return defaultOslist?.Split(",").FirstOrDefault() ?? "windows";
    }

    private UserCompatConfig GetUserCompatConfig(uint accountId)
    {
        if (accountIdToUserCompatConfig.TryGetValue(accountId, out var cachedConfig)) return cachedConfig;

        var config = new UserCompatConfig(UserCompatConfig.DefaultPath(accountId));
        accountIdToUserCompatConfig[accountId] = config;
        return config;
    }

    private long GetNormalizedStateFlags(uint appId)
    {
        var operation = ~(StateFlags.UpdateStarted | StateFlags.UpdateRunning);
        return (manifestMap[appId][KEY_STATE_FLAGS]?.AsUnsignedInteger() ?? 0) & (int)operation;
    }

    private void WithLock(Action Callback)
    {
        fileLock.Wait();
        try
        {
            Callback();
        }
        finally
        {
            fileLock.Release();
        }
    }
}
