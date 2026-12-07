using Playtron.Plugin;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace Steam.Cloud;

// Steam's client reads remotecache.vdf as the cloud state it last synced: the change number,
// and per file the cloud's sha. A local file whose sha differs from that baseline is a local change.
// So the cache only ever records what Steam Cloud lists, never what SteamBus hoped to upload.
public static class CloudCacheState
{
  public static async Task<bool> RecordAsync(
    RemoteCache cache,
    Func<Task<CCloud_GetAppFileChangelist_Response?>> listCloud,
    Func<IReadOnlyDictionary<string, LocalFile>> scanLocal,
    ERemoteStoragePlatform platform,
    IReadOnlyCollection<string> deleted,
    SyncState direction)
  {
    CCloud_GetAppFileChangelist_Response? cloud;
    try
    {
      cloud = await listCloud();
    }
    catch (Exception e)
    {
      Console.WriteLine("Could not list app {0}'s files in Steam Cloud, its remotecache.vdf stays as it was: {1}", cache.appid, e.Message);
      return false;
    }
    if (cloud == null || cloud.is_only_delta)
    {
      Console.WriteLine("Steam Cloud gave no full file list for app {0}, its remotecache.vdf stays as it was", cache.appid);
      return false;
    }
    try
    {
      if (File.Exists(cache.path)) cache.Reload();
      Record(cache, cloud, scanLocal(), platform, deleted, direction);
      cache.Save();
      return true;
    }
    catch (Exception e)
    {
      Console.WriteLine("Could not write app {0}'s remotecache.vdf: {1}", cache.appid, e);
      return false;
    }
  }

  // After an upload a local file that differs from the cloud is newer, so its baseline is the cloud's
  // copy and Steam sees a local change. After a download it is a copy that did not arrive, so it keeps
  // its old entry and the change number stays behind, and Steam still fetches the cloud's.
  public static void Record(
    RemoteCache cache,
    CCloud_GetAppFileChangelist_Response cloud,
    IReadOnlyDictionary<string, LocalFile> local,
    ERemoteStoragePlatform platform,
    IReadOnlyCollection<string> deleted,
    SyncState direction)
  {
    var entries = new Dictionary<string, RemoteCacheFile>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in cache.MapRemoteCacheFiles().Values) entries[entry.GetRemotePath()] = entry;
    var localFiles = new Dictionary<string, LocalFile>(local, StringComparer.OrdinalIgnoreCase);
    var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var allArrived = true;

    foreach (var file in cloud.files)
    {
      var prefix = cloud.path_prefixes.Count > 0 && file.ShouldSerializepath_prefix_index()
        ? cloud.path_prefixes[(int)file.path_prefix_index] : "";
      var path = $"{prefix}{file.file_name}";
      localFiles.TryGetValue(path, out var localFile);
      if ((file.platforms_to_sync & (uint)platform) == 0 && localFile == null) continue;
      listed.Add(path);

      var cloudEntry = new RemoteCacheFile(file, path);
      var persisted = file.persist_state == ECloudStoragePersistState.k_ECloudStoragePersistStatePersisted;
      var same = persisted ? localFile != null && localFile.Sha1() == cloudEntry.Sha : localFile == null;
      if (same)
      {
        if (localFile != null) cloudEntry.LocalTime = localFile.UpdateTime;
        entries[path] = cloudEntry;
      }
      else if (direction == SyncState.Upload)
      {
        entries[path] = cloudEntry;
      }
      else
      {
        allArrived = false;
      }
    }

    if (direction == SyncState.Upload)
    {
      // Not in the cloud: a local file that did not upload, or a deletion that went through.
      foreach (var path in localFiles.Keys.Concat(deleted))
        if (!listed.Contains(path)) entries.Remove(path);
    }

    var changeNumber = direction == SyncState.Upload || allArrived ? cloud.current_change_number : cache.GetChangeNumber();
    cache.Replace(changeNumber, entries.Values.OrderBy(entry => entry.GetRemotePath(), StringComparer.Ordinal));
  }
}
