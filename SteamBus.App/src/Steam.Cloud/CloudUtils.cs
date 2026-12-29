using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using Playtron.Plugin;
using Steam.Config;
using SteamKit2;
using SteamKit2.Internal;

namespace Steam.Cloud;

public enum EHTTPMethod
{
    Invalid,
    GET,
    HEAD,
    POST,
    PUT,
    DELETE,
    OPTIONS,
    PATCH
}

public class CloudUtils
{
    public struct AnalisisResult
    {
        public List<RemoteCacheFile> missingLocal;
        public List<LocalFile> changedLocal;
        // Whether one of changedLocal differs from its last sync, and not only from a newer one in the cloud.
        public bool changedSinceSync;
        public ConflictDetails conflictDetails;
    }

    public struct ConflictDetails
    {
        public ulong local;
        public ulong remote;
    }

    // The cloud paths an upload batch sends and the ones it removes from Steam Cloud. A save missing here
    // is as often one that never downloaded (a fresh install, a failed or pending download) as one the
    // game deleted, so only what LaunchRecord.Deletes allows is removed.
    public static (List<string> Upload, List<string> Delete) PlanUpload(AnalisisResult analysis, IReadOnlyList<string>? deletes = null) =>
        (analysis.changedLocal.Select(file => file.GetRemotePath()).ToList(), deletes?.ToList() ?? []);

    // Removes the saves the game deleted, in a batch of their own and only once every upload of the session
    // committed: in a rename, the old save must not leave the cloud before the new one is there. A delete
    // skipped here is not retried, and the file stays in the cloud.
    public static async Task<bool> DeleteAfterUploadsAsync(ICloudBatchApi api, uint appid, bool uploadsCommitted, IReadOnlyList<string> deletes)
    {
        if (deletes.Count == 0) return true;
        if (!uploadsCommitted)
        {
            Console.WriteLine("An upload failed, so the {0} cloud files the game removed stay for now", deletes.Count);
            return true;
        }
        var batch = await api.BeginAppUploadBatch(appid, [], [.. deletes]);
        if (batch == null) return false;
        var deleted = true;
        foreach (var path in deletes)
            if (await api.DeleteFileAsync(appid, path, batch.batch_id) == null) deleted = false;
        var result = deleted ? EResult.OK : EResult.Fail;
        return await api.CompleteAppUploadBatch(appid, batch.batch_id, (uint)result) != null && deleted;
    }

    public static AnalisisResult AnalyzeSaves(CCloud_GetAppFileChangelist_Response changelist, Dictionary<string, RemoteCacheFile> remoteFiles, Dictionary<string, LocalFile> localFiles, ERemoteStoragePlatform platformToSync)
    {
        AnalisisResult res = new() { missingLocal = [], changedLocal = [] };
        ConflictDetails conflictDetails = new() { local = 0, remote = 0 };
        Dictionary<string, string> filePathToSha = [];

        foreach (var file in changelist.files)
        {
            if ((file.platforms_to_sync & (uint)platformToSync) != (uint)platformToSync) continue;

            if (conflictDetails.remote < file.time_stamp)
                conflictDetails.remote = file.time_stamp;

            string shaHex = BitConverter.ToString(file.sha_file).Replace("-", "").ToLowerInvariant();

            var path = "";
            if (changelist.path_prefixes.Count > 0 && file.ShouldSerializepath_prefix_index())
            {
                path = changelist.path_prefixes[(int)file.path_prefix_index];
            }
            var cloudpath = $"{path}{file.file_name}";

            filePathToSha.Add(cloudpath, shaHex);
        }
        foreach (var file in remoteFiles)
        {
            if (!localFiles.TryGetValue(file.Key, out var localFile))
                res.missingLocal.Add(file.Value);
        }
        foreach (var file in localFiles)
        {
            // Steam's client skips empty files when it matches save patterns, and forgets their cloud entries.
            if (file.Value.Size == 0) continue;
            filePathToSha.TryGetValue(file.Key, out var asd);
            if (!remoteFiles.TryGetValue(file.Key, out var remoteFile))
            {
                res.changedLocal.Add(file.Value);
                res.changedSinceSync = true;
            }
            else if (remoteFile.Time < file.Value.UpdateTime && remoteFile.Sha1() != file.Value.Sha1())
            {
                res.changedLocal.Add(file.Value);
                res.changedSinceSync = true;
            }
            else if (filePathToSha.TryGetValue(file.Key, out var sha) && sha != file.Value.Sha1())
            {
                res.changedLocal.Add(file.Value);
                // A save put back from a copy has an older time.
                res.changedSinceSync |= remoteFile.Sha1() != file.Value.Sha1();
            }

            if (conflictDetails.local < file.Value.UpdateTime)
                conflictDetails.local = file.Value.UpdateTime;
        }

        res.conflictDetails = conflictDetails;

        return res;
    }


    public static async Task<(RemoteCacheFile, Exception?)> DownloadFileAsync(uint appid, RemoteCacheFile file, string fspath, SemaphoreSlim semaphore, HttpClient httpClient, ICloudFileApi steamCloud)
    {
        await semaphore.WaitAsync();
        try
        {
            var cloudpath = file.GetRemotePath();
            var response = await steamCloud.DownloadFileAsync(appid, cloudpath);
            if (response.encrypted)
            {
                Console.WriteLine("Encypted files aren't supported");
                throw new NotImplementedException();
            }
            // Prepare get request for actual file
            var http = response.use_https ? "https" : "http";
            var url = $"{http}://{response.url_host}{response.url_path}";
            var raw_file_size = response.raw_file_size;
            var file_size = response.file_size;
            if (file.PersistState == ECloudStoragePersistState.k_ECloudStoragePersistStateDeleted)
            {
                await Disk.ExecuteFileOpWithRetry(() =>
                {
                    if (File.Exists(fspath))
                        File.Delete(fspath);
                    return Task.CompletedTask;
                }, fspath, maxRetries: 8, delayMilliseconds: 50);

                return (file, null);
            }
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var header in response.request_headers)
            {
                request.Headers.Add(header.name, header.value); // Set headers that steam expects us to send to the CDN
            }
            // We can also make it return after headers were read, unsure how big files can get.


            var fileRes = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead);
            Console.WriteLine("Response for {0} received", cloudpath);
            fileRes.EnsureSuccessStatusCode();
            var fileData = await fileRes.Content.ReadAsStreamAsync() ?? throw new Exception("file stream error");
            var dirname = Path.GetDirectoryName(fspath);

            if (fileData != null && dirname != null)
            {
                if (dirname.Length > 0)
                    Directory.CreateDirectory(dirname);
                if (file_size != raw_file_size)
                {
                    Console.WriteLine("Got compressed file");
                    var zip = new ZipArchive(fileData);

                    await Disk.ExecuteFileOpWithRetry(() =>
                    {
                        zip.Entries[0].ExtractToFile(fspath, true);
                        return Task.CompletedTask;
                    }, fspath, maxRetries: 8, delayMilliseconds: 50);
                }
                else if (fileData != null)
                {
                    Console.WriteLine("Got uncompressed file");
                    await Disk.ExecuteFileOpWithRetry(async () =>
                    {
                        using FileStream fileH = File.Open(fspath, FileMode.Create);
                        await fileData.CopyToAsync(fileH);
                    }, fspath, maxRetries: 8, delayMilliseconds: 50);
                }
            }

            await Disk.ExecuteFileOpWithRetry(() =>
            {
                File.SetLastWriteTimeUtc(fspath, DateTime.UnixEpoch.AddSeconds(file.RemoteTime));
                return Task.CompletedTask;
            }, fspath, maxRetries: 8, delayMilliseconds: 50);
        }
        catch (Exception e)
        {
            return (file, e);
        }
        finally
        {
            semaphore.Release();
        }
        return (file, null);
    }

    public static async Task<(RemoteCacheFile, Exception?)> UploadFileAsync(uint appid, RemoteCacheFile file, string fspath, ulong batch, SemaphoreSlim semaphore, HttpClient httpClient, ICloudFileApi steamCloud)
    {
        await semaphore.WaitAsync();
        try
        {
            var cloudpath = file.GetRemotePath();
            byte[] sha_hash = new byte[20];
            // Sent uncompressed: Steam takes a file whose size equals its raw size as is.
            using var fileContents = File.OpenRead(fspath);

            for (int i = 0; i < sha_hash.Length; i++)
            {
                string hex = file.Sha.Substring(i * 2, 2);
                sha_hash[i] = Convert.ToByte(hex, 16);
            }
            var response = await steamCloud.ClientBeginFileUpload(appid, cloudpath, sha_hash, (uint)fileContents.Length, file.Size, file.LocalTime, file.PlatformsToSync, batch);
            Exception? transferError = null;
            try
            {
                await TransferAsync(response, fileContents, httpClient);
            }
            catch (Exception e)
            {
                transferError = e;
            }
            // Steam refuses every later upload of a begun file (Busy) unless it is committed before the
            // batch completes, so a failed transfer is still committed, as failed.
            var commitRes = await steamCloud.CientCommitFileUpload(appid, transferError == null, cloudpath, sha_hash);
            if (transferError != null) ExceptionDispatchInfo.Throw(transferError);
            if (commitRes == null) throw new Exception("Failed to commit file");
            Console.WriteLine("File {0} is commited?: {1}", cloudpath, commitRes.file_committed);
        }
        catch (Exception e)
        {
            return (file, e);
        }
        finally
        {
            semaphore.Release();
        }
        return (file, null);
    }

    static async Task TransferAsync(CCloud_ClientBeginFileUpload_Response response, Stream fileContents, HttpClient httpClient)
    {
        if (response.encrypt_file)
        {
            throw new Exception("encryption is unsupported");
        }
        foreach (var request in response.block_requests)
        {
            string http = request.use_https ? "https" : "http";
            string url = $"{http}://{request.url_host}{request.url_path}";
            Console.WriteLine("Uploading to {0}", url);
            // These methods are a guess, I assume Steam uses same http method codes here as in steamworks 
            HttpMethod httpMethod = (EHTTPMethod)request.http_method switch
            {
                EHTTPMethod.GET => HttpMethod.Get,
                EHTTPMethod.HEAD => HttpMethod.Head,
                EHTTPMethod.POST => HttpMethod.Post,
                EHTTPMethod.DELETE => HttpMethod.Delete,
                EHTTPMethod.OPTIONS => HttpMethod.Options,
                EHTTPMethod.PATCH => HttpMethod.Patch,
                EHTTPMethod.PUT => HttpMethod.Put,
                _ => HttpMethod.Put
            };
            var httpRequest = new HttpRequestMessage(httpMethod, url);
            if (request.ShouldSerializeexplicit_body_data())
            {
                httpRequest.Content = new ByteArrayContent(request.explicit_body_data);
            }
            else
            {
                var offset = request.ShouldSerializeblock_offset() ? (long)request.block_offset : 0;
                var length = request.ShouldSerializeblock_length() ? (int)request.block_length : (int)(fileContents.Length - offset);
                // Always a body, even an empty one: without it the content headers Steam signed are dropped and storage answers 403.
                var block = new byte[length];
                fileContents.Seek(offset, SeekOrigin.Begin);
                await fileContents.ReadExactlyAsync(block);
                httpRequest.Content = new ByteArrayContent(block);
            }

            foreach (var header in request.request_headers)
            {
                // Sent as given: Steam's Content-Disposition ends in ';', which .NET's parser rejects.
                if (!httpRequest.Headers.TryAddWithoutValidation(header.name, header.value))
                    httpRequest.Content?.Headers.TryAddWithoutValidation(header.name, header.value);
            }
            var httpRes = await httpClient.SendAsync(httpRequest);
            // Gracefully handle errors
            httpRes.EnsureSuccessStatusCode();
        }
    }

    // Where a cloud file lives on disk, given the save locations of the game
    public static string LocalPathOf(string cloudPath, CloudPathObject[] paths)
    {
        var fspath = cloudPath;
        foreach (var location in paths)
        {
            // If there is no variable, we want a default location
            if (location.alias.Length == 0)
            {
                if (fspath[0] != '%')
                {
                    fspath = Path.Join(location.path, fspath);
                }
                continue;
            }
            var newpath = fspath.Replace(location.alias, location.path, StringComparison.CurrentCultureIgnoreCase);
            if (newpath != fspath)
            {
                fspath = newpath;
                break;
            }
        }
        return fspath;
    }

    // Maps each file to its place on disk and backs up the ones a download would overwrite or delete, before any is written
    public static List<(RemoteCacheFile File, string Path)> PrepareDownload(uint accountId, uint appId, IEnumerable<RemoteCacheFile> files, CloudPathObject[] paths, SaveBackup backup)
    {
        var targets = files.Select(file => (File: file, Path: LocalPathOf(file.GetRemotePath(), paths))).ToList();
        backup.Backup(accountId, appId, "download", targets.Select(target => new SaveFile(target.File.GetRemotePath(), target.Path)));
        return targets;
    }

    // Splits path after the variable
    public static (string, string) SplitRootPath(string path)
    {
        var percentageSign = path.IndexOf('%', 1);
        if (percentageSign == -1)
        {
            return ("", path);
        }

        return (path[1..percentageSign++], path[percentageSign..]);
    }
}