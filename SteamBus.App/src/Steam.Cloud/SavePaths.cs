using Playtron.Plugin;
using Steam.Config;
using Steam.Session;
using SteamKit2;

namespace Steam.Cloud;

public static class SavePaths
{
  // Empty only when Steam's full app info says the game has no Steam Cloud. Without that info the
  // locations are unknown, and an empty answer would let Playserve drop a pending save upload.
  public static CloudPathObject[] ResolveKnown(uint appId, KeyValue? appInfo, string platform, SteamID steamId, string? installedPath)
  {
    if (appInfo == null || !SteamSession.HasFullInfo(appId, appInfo))
      throw DbusExceptionHelper.ThrowContentNotFound($"Steam's app info for {appId} is not available, so its save locations are unknown");
    return Resolve(appId, appInfo, platform, steamId, installedPath);
  }

  // The save locations of a game from its app info: the Steam Cloud API folder, then each Auto-Cloud root.
  // Windows roots stay as C:/Users/{USER}/... for the caller to map into the prefix the game runs in.
  public static CloudPathObject[] Resolve(uint appId, KeyValue appInfo, string platform, SteamID steamId, string? installedPath)
  {
    List<CloudPathObject> results = [];
    List<KeyValue> overrides = [];
    var ufs = appInfo["ufs"];

    if (ufs.Children.Count == 0 || ufs["maxnumfiles"].AsInteger() == 0) return [];

    // Get overrides that match this platform
    foreach (var rootoverride in ufs["rootoverrides"].Children)
    {
      var os = rootoverride["os"].AsString()?.ToLower();
      if (os != platform) continue;
      overrides.Add(rootoverride);
    }

    var savefiles = ufs["savefiles"].Children;
    // Unsure if usage of remote directory is bound to the number of savefiles or even its existance.
    var defaultPath = RemoteCache.GetRemoteSavePath(steamId.AccountID, appId);

    results.Add(new CloudPathObject { alias = "", path = defaultPath, recursive = true, pattern = "*", platforms = [] });


    foreach (var location in savefiles)
    {
      List<string> platforms = [];
      if (location["platforms"].Children.Count != 0)
      {
        var matched = false;
        foreach (var locPlatform in location["platforms"].Children)
        {
          var platformToCheck = locPlatform.AsString()?.ToLower() ?? "";
          if (platformToCheck != "all") platforms.Add(platformToCheck);
          if (!matched) matched = platformToCheck == "all" || platformToCheck == platform;
        }
        if (!matched) continue;
      }
      var root = location["root"].AsString()!;
      var path = location["path"].AsString()!;
      // Remove . characters from the path
      path = string.Join('/', path.Split(['/', '\\']).Where(path => path.Length != 1 || path[0] != '.'));
      var pattern = location["pattern"].AsString()!;
      var recursive = location["recursive"].AsBoolean(defaultValue: false);
      path = path.Replace("{64BitSteamID}", steamId.ConvertToUInt64().ToString(), StringComparison.CurrentCultureIgnoreCase);
      path = path.Replace("{Steam3AccountID}", steamId.AccountID.ToString(), StringComparison.CurrentCultureIgnoreCase);

      if (root == "gameinstall")
      {
        root = "GameInstall"; // The GameInstall is used for downloads, not sure if steam has distinction betweeen lower and PascalCase, I don't want to find out about that the hard way
      }
      var alias = $"%{root}%{path}";

      // Apply overrides
      foreach (var rootoverride in overrides)
      {
        if (rootoverride["root"].AsString() != root) continue;
        root = rootoverride["useinstead"].AsString();
        var addpath = rootoverride["addpath"].AsString();
        if (addpath != null)
        {
          path = addpath + path;
        }
        var transforms = rootoverride["pathtransforms"];
        foreach (var transform in transforms.Children)
        {
          var find = transform["find"].AsString();
          var replace = transform["replace"].AsString();
          if (!string.IsNullOrEmpty(find) && replace != null)
          {
            // The path is kept with / separators above, so a find or replace written with \ is read the same way.
            path = path.Replace(find.Replace('\\', '/'), replace.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
          }
        }
      }

      var mappedroot = root;

      var home = Environment.GetEnvironmentVariable("HOME") ?? "~";
      switch (root)
      {
        case "GameInstall":
          mappedroot = "{INSTALL}";
          if (installedPath != null)
          {
            mappedroot = installedPath;
          }
          break;
        case "WinMyDocuments":
          mappedroot = "C:/Users/{USER}/Documents";
          break;
        case "WinAppDataLocal":
          mappedroot = "C:/Users/{USER}/AppData/Local";
          break;
        case "WinAppDataLocalLow":
          mappedroot = "C:/Users/{USER}/AppData/LocalLow";
          break;
        case "WinAppDataRoaming":
          mappedroot = "C:/Users/{USER}/AppData/Roaming";
          break;
        case "WinSavedGames":
          mappedroot = "C:/Users/{USER}/Saved Games";
          break;
        case "MacHome":
        case "LinuxHome":
          mappedroot = home;
          break;
        case "MacAppSupport":
          mappedroot = Path.Join(home, "Library/Application Support");
          break;
        case "MacDocuments":
          mappedroot = Path.Join(home, "Documents");
          break;
        case "MacCaches":
          mappedroot = Path.Join(home, "Library/Caches");
          break;
        case "LinuxXdgDataHome":
          var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Join(home, ".local/share");
          mappedroot = xdgData;
          break;
        case "LinuxXdgConfigHome":
          var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Join(home, ".config");
          mappedroot = xdgConfig;
          break;
        default:
          throw new Exception($"Unknown root name {root}");
      }
      var newPath = Path.Join(mappedroot, path);
      results.Add(new CloudPathObject { alias = alias, path = newPath, recursive = recursive, pattern = pattern, platforms = [.. platforms] });
    }
    return [.. results];
  }

  // Maps C:/ save locations into the Proton prefix Steam and Playserve give the game, beside its library's "common"
  public static CloudPathObject[] InProtonPrefix(CloudPathObject[] paths, uint appId, string installedPath)
  {
    var steamapps = Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(installedPath)));
    if (steamapps == null) return [.. paths.Where(location => !IsWindowsPath(location.path))];
    var driveC = Path.Join(steamapps, "compatdata", appId.ToString(), "pfx", "drive_c");

    return [.. paths.Select(location => IsWindowsPath(location.path)
      ? new CloudPathObject
      {
        alias = location.alias,
        path = Path.Join(driveC, WinePath(location.path[3..])),
        recursive = location.recursive,
        pattern = location.pattern,
        platforms = location.platforms,
      }
      : location)];
  }

  // Proton names the folders users/steamuser
  static string WinePath(string path)
  {
    path = path.Replace("{USER}", "steamuser");
    return path.StartsWith("Users/", StringComparison.OrdinalIgnoreCase) ? "users/" + path[6..] : path;
  }

  static bool IsWindowsPath(string path) => path.StartsWith("C:/", StringComparison.OrdinalIgnoreCase);
}
