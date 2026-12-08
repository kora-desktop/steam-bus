using Playtron.Plugin;
using Steam.Config;
using SteamKit2;

namespace Steam.Cloud;

// Without its rules yet: every save on the device is recorded and every cloud save missing here is
// deleted, as uploads did before they stopped deleting.
public sealed class LaunchRecord(IReadOnlyDictionary<string, string> synced)
{
  public IReadOnlyDictionary<string, string> Synced { get; } = synced;

  public static LaunchRecord Take(IReadOnlyDictionary<string, LocalFile> local, IReadOnlyDictionary<string, RemoteCacheFile> cache) =>
    new(local.ToDictionary(file => file.Key, file => file.Value.Sha1()));

  public static (List<string> Delete, string? Refused) Deletes(
    LaunchRecord? record,
    IReadOnlyDictionary<string, LocalFile> local,
    IReadOnlyDictionary<string, RemoteCacheFile> cache,
    bool cloudChanged) =>
    (cache.Keys.Where(path => !local.ContainsKey(path)).ToList(), null);
}

public class LaunchRecords(Func<DateTime>? clock = null)
{
  public static readonly TimeSpan DownloadValidFor = TimeSpan.FromMinutes(30);

  CloudPathObject[]? paths;
  LaunchRecord? record;

  public void DownloadStarted(uint app) { }

  public void DownloadCompleted(uint account, uint app, CloudPathObject[] paths) => this.paths = paths;

  public CloudPathObject[]? DownloadedFor(uint account, uint app) => paths;

  public void Launched(uint account, uint app, LaunchRecord? record) => this.record = record ?? this.record;

  public void Forget(uint app) { }

  public LaunchRecord? TakeForUpload(uint account, uint app) => record;
}
