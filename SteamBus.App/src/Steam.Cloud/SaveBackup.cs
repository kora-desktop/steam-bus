using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xdg.Directories;

namespace Steam.Cloud;

// A save file on disk and its Steam Cloud name, like %WinAppDataLocalLow%Studio/Game/slot1.dat
public record SaveFile(string CloudPath, string LocalPath);

public enum SaveBackupResult
{
  Saved,
  NothingToBackUp,
  SameAsNewest,
  TooLarge,
  Failed,
}

// Keeps copies of a game's local saves from before Steam Cloud could replace them, outside every folder Steam syncs.
public class SaveBackup
{
  public const int DEFAULT_KEEP = 5;
  public const long DEFAULT_MAX_BYTES_PER_GAME = 256L * 1024 * 1024;
  public const string MANIFEST_NAME = "backup.json";
  const int MIN_KEPT = 2;
  const string PARTIAL_PREFIX = ".partial-";

  static readonly object gate = new();

  readonly string root;
  readonly int keep;
  readonly long maxBytesPerGame;
  readonly Func<DateTime> now;

  public SaveBackup(string root, int keep = DEFAULT_KEEP, long maxBytesPerGame = DEFAULT_MAX_BYTES_PER_GAME, Func<DateTime>? now = null)
  {
    this.root = root;
    this.keep = Math.Max(MIN_KEPT, keep);
    this.maxBytesPerGame = maxBytesPerGame;
    this.now = now ?? (() => DateTime.UtcNow);
  }

  public static string DefaultRoot() => Path.Join(BaseDirectory.DataHome, "steambus", "save-backups");

  public string GameDirectory(uint accountId, uint appId) => Path.Join(root, accountId.ToString(), appId.ToString());

  // Complete backups of one game, oldest first
  public List<string> List(uint accountId, uint appId)
  {
    var dir = GameDirectory(accountId, appId);
    if (!Directory.Exists(dir)) return [];
    return [.. Directory.GetDirectories(dir)
      .Where(path => !Path.GetFileName(path).StartsWith('.') && File.Exists(Path.Join(path, MANIFEST_NAME)))
      .Order(StringComparer.Ordinal)];
  }

  // Never throws: a backup that fails must not stop the download or the launch it runs before.
  public SaveBackupResult Backup(uint accountId, uint appId, string reason, IEnumerable<SaveFile> files)
  {
    string? partial = null;
    try
    {
      lock (gate)
      {
        var entries = Entries(files);
        if (entries.Count == 0) return SaveBackupResult.NothingToBackUp;

        var size = entries.Sum(entry => new FileInfo(entry.File.LocalPath).Length);
        if (size > maxBytesPerGame)
        {
          Console.Error.WriteLine($"Save backup of app {appId} before {reason} skipped: its {entries.Count} save files hold {size} bytes, over the {maxBytesPerGame} bytes kept per game");
          return SaveBackupResult.TooLarge;
        }

        var gameDir = GameDirectory(accountId, appId);
        var existing = List(accountId, appId);
        var newest = existing.LastOrDefault();
        var hash = ContentHash(entries.Select(entry => (entry.Name, HashFile(entry.File.LocalPath))));
        if (newest != null && ReadHash(newest) == hash)
        {
          Console.WriteLine($"Save backup of app {appId} before {reason} skipped: the saves equal the newest backup {newest}");
          return SaveBackupResult.SameAsNewest;
        }

        Directory.CreateDirectory(gameDir);
        RemovePartials(gameDir);
        partial = Path.Join(gameDir, PARTIAL_PREFIX + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(partial);

        // Hash what was copied, so the manifest matches the backup even if the game wrote in between
        var copied = new List<Dictionary<string, object>>();
        var copiedHashes = new List<(string, string)>();
        foreach (var (name, file) in entries)
        {
          var target = Path.Join(partial, name);
          var sha = CopyAndHash(file.LocalPath, target);
          File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file.LocalPath));
          copiedHashes.Add((name, sha));
          copied.Add(new() { ["path"] = name, ["original"] = file.LocalPath, ["cloud"] = file.CloudPath, ["size"] = new FileInfo(target).Length, ["sha256"] = sha });
        }

        var created = now();
        var manifest = new Dictionary<string, object>
        {
          ["app"] = appId,
          ["reason"] = reason,
          ["created"] = created.ToString("O"),
          ["hash"] = ContentHash(copiedHashes),
          ["files"] = copied,
        };
        File.WriteAllText(Path.Join(partial, MANIFEST_NAME), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        var final = UniqueName(gameDir, $"{created:yyyyMMdd'T'HHmmss.fff'Z'}-{reason}");
        Directory.Move(partial, final);
        partial = null;
        Console.WriteLine($"Backed up {entries.Count} save files of app {appId} before {reason} to {final}");

        Prune(accountId, appId);
        return SaveBackupResult.Saved;
      }
    }
    catch (Exception exception)
    {
      Console.Error.WriteLine($"SAVE BACKUP FAILED for app {appId} before {reason}, continuing without one: {exception}");
      if (partial != null)
      {
        try { Directory.Delete(partial, true); } catch (Exception) { }
      }
      return SaveBackupResult.Failed;
    }
  }

  // Drops the oldest backups past the count or size limit, always keeping the two newest: the one before the latest
  // may be the good copy from before a bad cloud download, and the next launch makes a new backup.
  void Prune(uint accountId, uint appId)
  {
    var backups = List(accountId, appId);
    var sizes = backups.ToDictionary(path => path, DirectorySize);
    var total = sizes.Values.Sum();
    while (backups.Count > MIN_KEPT && (backups.Count > keep || total > maxBytesPerGame))
    {
      var oldest = backups[0];
      backups.RemoveAt(0);
      total -= sizes[oldest];
      try
      {
        Directory.Delete(oldest, true);
        Console.WriteLine($"Removed old save backup {oldest}");
      }
      catch (Exception exception)
      {
        Console.Error.WriteLine($"Unable to remove old save backup {oldest}: {exception.Message}");
      }
    }
  }

  // Backup-relative names for the files that exist, one per name
  static List<(string Name, SaveFile File)> Entries(IEnumerable<SaveFile> files)
  {
    var entries = new List<(string, SaveFile)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var file in files)
    {
      if (!File.Exists(file.LocalPath)) continue;
      var name = BackupName(file.CloudPath);
      if (seen.Add(name)) entries.Add((name, file));
    }
    entries.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
    return entries;
  }

  // %WinAppDataLocalLow%Studio/Game/slot.dat becomes WinAppDataLocalLow/Studio/Game/slot.dat, and a Steam Cloud API file goes under remote/
  public static string BackupName(string cloudPath)
  {
    var (rootName, relative) = CloudUtils.SplitRootPath(cloudPath);
    var parts = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
      .Where(part => part != ".")
      .Select(part => part == ".." ? "_" : part);
    var first = rootName.Length == 0 ? "remote" : rootName.Replace('/', '_').Replace('\\', '_');
    return Path.Join(parts.Prepend(first).ToArray());
  }

  static string ContentHash(IEnumerable<(string Name, string Sha)> files)
  {
    var text = new StringBuilder();
    foreach (var (name, sha) in files.OrderBy(file => file.Name, StringComparer.Ordinal))
      text.Append(name).Append('\0').Append(sha).Append('\n');
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
  }

  static string HashFile(string path)
  {
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
  }

  static string CopyAndHash(string source, string target)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    using var input = File.OpenRead(source);
    using var output = File.Create(target);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new byte[81920];
    int read;
    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
    {
      hash.AppendData(buffer, 0, read);
      output.Write(buffer, 0, read);
    }
    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
  }

  static string? ReadHash(string backup)
  {
    try
    {
      using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Join(backup, MANIFEST_NAME)));
      return manifest.RootElement.GetProperty("hash").GetString();
    }
    catch (Exception)
    {
      return null;
    }
  }

  // The saves only, so the limit means the same for small and large games
  static long DirectorySize(string path) =>
    new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories)
      .Where(file => file.FullName != Path.Join(path, MANIFEST_NAME))
      .Sum(file => file.Length);

  static string UniqueName(string dir, string name)
  {
    var path = Path.Join(dir, name);
    for (var i = 1; Directory.Exists(path); i++) path = Path.Join(dir, $"{name}-{i}");
    return path;
  }

  // Left behind when SteamBus stopped during a backup
  static void RemovePartials(string gameDir)
  {
    foreach (var stale in Directory.GetDirectories(gameDir, PARTIAL_PREFIX + "*"))
    {
      try { Directory.Delete(stale, true); } catch (Exception) { }
    }
  }
}
