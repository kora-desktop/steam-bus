using Playtron.Plugin;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace Steam.Cloud;

// The saves on this device that held the cloud's copy when the game started, by cloud path and sha.
// Steam's client keeps the same "launch record" and, without one, deletes nothing at exit.
public sealed class LaunchRecord(IReadOnlyDictionary<string, string> synced)
{
  public IReadOnlyDictionary<string, string> Synced { get; } = synced;

  public static LaunchRecord Take(IReadOnlyDictionary<string, LocalFile> local, IReadOnlyDictionary<string, RemoteCacheFile> cache)
  {
    var synced = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (path, file) in local)
    {
      if (!cache.TryGetValue(path, out var entry) || !Persisted(entry)) continue;
      if (string.Equals(entry.Sha, file.Sha1(), StringComparison.OrdinalIgnoreCase)) synced[path] = entry.Sha;
    }
    return new(synced);
  }

  // The cloud files to delete at the session's upload: recorded at launch, unchanged in the cloud since,
  // and gone from this device now. Refused whole when the evidence is weak; the reason is returned.
  public static (List<string> Delete, string? Refused) Deletes(
    LaunchRecord? record,
    IReadOnlyDictionary<string, LocalFile> local,
    IReadOnlyDictionary<string, RemoteCacheFile> cache,
    bool cloudChanged)
  {
    if (record == null) return ([], "no launch record for this session");
    if (local.Count == 0) return ([], "the save folders are empty or missing");
    if (cloudChanged) return ([], "Steam Cloud changed since this device last synced");

    var present = new HashSet<string>(local.Keys, StringComparer.OrdinalIgnoreCase);
    var cloudFiles = cache.Values.Where(Persisted).ToList();
    var delete = cloudFiles
      .Where(entry => record.Synced.TryGetValue(entry.GetRemotePath(), out var sha)
        && string.Equals(sha, entry.Sha, StringComparison.OrdinalIgnoreCase)
        && !present.Contains(entry.GetRemotePath()))
      .Select(entry => entry.GetRemotePath())
      .ToList();
    if (delete.Count > 0 && delete.Count * 2 >= cloudFiles.Count)
      return ([], $"{delete.Count} of the game's {cloudFiles.Count} cloud files would go");
    return (delete, null);
  }

  static bool Persisted(RemoteCacheFile entry) =>
    entry.PersistState == ECloudStoragePersistState.k_ECloudStoragePersistStatePersisted;
}

// One launch record per game, kept in memory only: after a SteamBus restart, a reboot or a crash there
// is none, so an upload queued from then deletes nothing.
public class LaunchRecords(Func<DateTime>? clock = null)
{
  // Playserve downloads right before it launches; an older download says little about the saves now.
  public static readonly TimeSpan DownloadValidFor = TimeSpan.FromMinutes(30);

  readonly Func<DateTime> now = clock ?? (() => DateTime.UtcNow);
  readonly object gate = new();
  readonly Dictionary<uint, (uint Account, CloudPathObject[] Paths, DateTime At)> downloaded = [];
  readonly Dictionary<uint, (uint Account, LaunchRecord Record)> launched = [];

  // A new download makes the last one and the record of the launch after it stale.
  public void DownloadStarted(uint app) => Forget(app);

  public void DownloadCompleted(uint account, uint app, CloudPathObject[] paths)
  {
    lock (gate) downloaded[app] = (account, paths, now());
  }

  // The save paths of the complete download this launch follows, or null when there was none.
  public CloudPathObject[]? DownloadedFor(uint account, uint app)
  {
    lock (gate)
    {
      return downloaded.TryGetValue(app, out var download) && download.Account == account && now() - download.At <= DownloadValidFor
        ? download.Paths : null;
    }
  }

  // A launch uses up the download before it; without a record its upload deletes nothing.
  public void Launched(uint account, uint app, LaunchRecord? record)
  {
    lock (gate)
    {
      downloaded.Remove(app);
      if (record == null) launched.Remove(app);
      else launched[app] = (account, record);
    }
  }

  // Install, uninstall and offline launches leave no record a later upload could trust.
  public void Forget(uint app)
  {
    lock (gate)
    {
      downloaded.Remove(app);
      launched.Remove(app);
    }
  }

  // The record for the upload that ends the session; a second upload gets none.
  public LaunchRecord? TakeForUpload(uint account, uint app)
  {
    lock (gate)
    {
      return launched.Remove(app, out var launch) && launch.Account == account ? launch.Record : null;
    }
  }
}
