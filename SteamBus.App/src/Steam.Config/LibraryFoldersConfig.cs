using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;


namespace Steam.Config;

/*
"libraryfolders"
{
    "0"
    {
        "path"          ".../.local/share/Steam"
        "label"         ""
        "contentid"             "9188593632319197941"
        "totalsize"             "0"
        "update_clean_bytes_tally"              "649081694"
        "time_last_update_verified"             "1736267851"
        "apps"
        {
                "123"                "0"
        }
    }
}
*/

public class LibraryFoldersConfig
{
    // Mount points of the drives Playserve named
    private static readonly ConcurrentDictionary<string, bool> drives = [];

    private KeyValue? data;
    public string path;

    public const string FILENAME = "libraryfolders.vdf";
    public const string EXTERNAL_FILENAME = "libraryfolder.vdf";

    // Content of the main libraryfolders config file
    const string DEFAULT_MAIN_LIBRARY_FOLDERS_CONTENT = """
    "libraryfolder"
    {
    }
    """;

    // Content of the library folders config file that goes inside the library folder
    const string DEFAULT_EXTERNAL_LIBRARY_FOLDERS_CONTENT = """
    "libraryfolder"
    {
        "contentid"             ""
        "label"         ""
    }
    """;

    /// <summary>
    /// Load the local config from the given custom path
    /// </summary>
    /// <param name="path"></param>
    private LibraryFoldersConfig(string path)
    {
        this.path = path;
    }

    /// <summary>
    /// Creates a new instance of the LibraryFoldersConfig with the default path
    /// </summary>
    /// <returns></returns>
    public static async Task<LibraryFoldersConfig> CreateAsync()
    {
        var config = new LibraryFoldersConfig(DefaultPath());
        await config.Reload();
        return config;
    }

    /// <summary>
    /// Remembers a drive. Its library is listed once it has one, which only an app installed on it or
    /// moved to it makes: until then nothing is written to the drive
    /// </summary>
    public static void AddDrive(string mountPoint)
    {
        if (!mountPoint.StartsWith("/etc")) drives[mountPoint] = true;
    }

    /// <summary>
    /// Returns the default path to libraryfolders.vdf: "~/.local/share/Steam/config/libraryfolders.vdf"
    /// </summary>
    /// <returns></returns>
    public static string DefaultPath()
    {
        string baseDir = SteamConfig.GetConfigDirectory();
        return Path.Join(baseDir, "config", FILENAME);
    }

    /// <summary>
    /// Load the configuration file from the filesystem
    /// </summary>
    /// <returns></returns>
    public async Task Reload()
    {
        if (File.Exists(path))
        {
            var stream = File.OpenText(this.path);
            var content = await stream.ReadToEndAsync();
            this.data = KeyValue.LoadFromString(content);
            stream.Close();
        }
        else
            await CreateFile();

        var hasNewEntry = false;
        if (!IsListed(SteamConfig.GetConfigDirectory()))
        {
            AddDiskEntry(await Disk.GetMountPath());
            hasNewEntry = true;
        }

        // Also lists again what a Steam client that did not know the library left out when it ended
        foreach (var mountPoint in drives.Keys)
        {
            var library = LibraryPath(mountPoint);
            if (IsListed(library) || !Directory.Exists(Path.Join(library, "steamapps"))) continue;

            try
            {
                hasNewEntry = true;
                AddDiskEntry(mountPoint);
            }
            catch (Exception err)
            {
                Console.Error.WriteLine($"Error adding drive to library, err:{err}");
            }
        }

        if (hasNewEntry) Save();
    }

    bool IsListed(string library) => data?.Children.Any((entry) => entry["path"]?.AsString() == library) ?? false;

    // Steam's own directory on the main disk
    static string LibraryPath(string mountPoint) =>
        Disk.IsMountPointMainDisk(mountPoint) ? SteamConfig.GetConfigDirectory() : Path.Join(mountPoint, "SteamLibrary");

    /// <summary>
    /// Creates the file in case it didn't exist
    /// </summary>
    /// <returns></returns>
    async Task CreateFile()
    {
        DirectoryInfo parentDirectory = new DirectoryInfo(path).Parent!;
        Directory.CreateDirectory(parentDirectory.FullName);
        await File.WriteAllTextAsync(path, DEFAULT_MAIN_LIBRARY_FOLDERS_CONTENT);
        this.data = KeyValue.LoadFromString(DEFAULT_MAIN_LIBRARY_FOLDERS_CONTENT);
    }

    /// <summary>
    /// Save the configuration
    /// </summary>
    public void Save()
    {
        Disk.EnsureParentFolderExists(path);
        this.data?.SaveToFileWithAtomicRename(this.path);

        var otherPath = Path.Join(SteamConfig.GetConfigDirectory(), "steamapps", FILENAME);
        this.data?.SaveToFileWithAtomicRename(otherPath);
    }

    /// <summary>
    /// Adds an entry to the libraryfolders config and makes the library on the drive
    /// </summary>
    /// <param name="mountPoint"></param>
    public void AddDiskEntry(string mountPoint)
    {
        var installPath = LibraryPath(mountPoint);
        var isNewEntry = !IsListed(installPath);
        if (isNewEntry)
        {
            var index = data!.Children.Count.ToString();
            var newEntry = new KeyValue(index);
            newEntry["path"] = new KeyValue("path", installPath);
            newEntry["label"] = new KeyValue("label", "");
            newEntry["contentid"] = new KeyValue("contentid", "");
            newEntry["totalsize"] = new KeyValue("totalsize", "0");
            newEntry["update_clean_bytes_tally"] = new KeyValue("update_clean_bytes_tally", "0");
            newEntry["time_last_update_verified"] = new KeyValue("time_last_update_verified", "0");
            newEntry["apps"] = new KeyValue("apps");
            data[index] = newEntry;
        }

        string baseDir = SteamConfig.GetConfigDirectory();
        var steamappsFolder = Path.Join(baseDir, "steamapps");

        if (!Directory.Exists(steamappsFolder))
            Directory.CreateDirectory(steamappsFolder);

        CreateLibraryFile(installPath);

        if (isNewEntry)
            Console.WriteLine($"Added {mountPoint} to steam library folder");
    }

    static void CreateLibraryFile(string library)
    {
        var file = Path.Join(library, EXTERNAL_FILENAME);
        if (library == SteamConfig.GetConfigDirectory() || File.Exists(file)) return;

        Disk.EnsureParentFolderExists(file);
        KeyValue.LoadFromString(DEFAULT_EXTERNAL_LIBRARY_FOLDERS_CONTENT)!.SaveToFileWithAtomicRename(file);
    }

    /// <summary>
    /// Get the install directory of the first library listed on a drive, and make it if it is gone
    /// </summary>
    /// <param name="mountPoint"></param>
    /// <returns></returns>
    public string? GetInstallDirectory(string mountPoint)
    {
        var isMainDisk = Disk.IsMountPointMainDisk(mountPoint);

        foreach (var entry in data!.Children)
        {
            var path = entry["path"]?.AsString();
            if (path == null) continue;

            // With the slash: the library of a drive "Games1" is not on the drive "Games"
            if (isMainDisk ? path != LibraryPath(mountPoint) : !path.StartsWith($"{mountPoint}/")) continue;

            CreateLibraryFile(path);
            var finalPath = Path.Join(path, "steamapps", "common");
            Directory.CreateDirectory(finalPath);
            return finalPath;
        }

        return null;
    }

    /// <summary>
    /// Gets a list of all the install directories
    /// </summary>
    /// <returns></returns>
    public List<string> GetInstallDirectories()
    {
        var dirs = new List<string>();

        foreach (var entry in data!.Children)
        {
            var path = entry["path"]?.AsString();

            if (path != null)
            {
                var finalPath = Path.Join(path, "steamapps", "common");
                dirs.Add(finalPath);
            }
        }

        return dirs;
    }
}

