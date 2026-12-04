using Microsoft.Extensions.Logging;
using SimcProfileParser.Interfaces.DataSync;
using SimcProfileParser.Model.DataSync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SimcProfileParser.DataSync
{
    /// <summary>
    /// The intent of this class is to manage access to the raw data files. 
    /// </summary>
    internal class RawFileService(ILogger<RawFileService> logger, HttpClient httpClient = null) : IRawFileService
    {
        private string BaseFileDirectory = Path.Combine(AppContext.BaseDirectory, "SimcDataCache");
        private readonly string _rawFileCacheDataFile = "FileDownloadCache.json";
        protected List<FileETag> _rawFileEtagCacheData = new();
        private static readonly HttpClient sharedClient = new();
        private readonly HttpClient downloadClient = httpClient ?? sharedClient;

        /// <summary>
        /// How long to keep using cached files after a failed request before trying again, so that reads stay fast offline
        /// </summary>
        private static readonly TimeSpan retryDelay = TimeSpan.FromMinutes(1);
        /// <summary>
        /// When to next try a host (if it couldn't be reached) or URL (if it returned an error)
        /// </summary>
        private readonly Dictionary<string, DateTime> retryTimes = [];

        private readonly string rawDataFileExtension = "raw";
        private bool usePtrData = false;
        private string useBranchName = "midnight";
        // File names are relative to engine/dbc/generated/, or to engine/ if they include a path, e.g. "dbc/sc_extra_data"
        internal string _getUrl(string fileName) => "https://raw.githubusercontent.com/simulationcraft/simc/"
                + useBranchName + "/engine/"
                + (fileName.Contains('/') ? fileName : "dbc/generated/" + fileName)
                + (usePtrData ? "_ptr" : "")
                + ".inc";

        public async Task<string> GetFileContentsAsync(CacheFileConfiguration configuration, string localRawFile)
        {
            // Always: If we download a raw file or generate a.json file, we must update FileDownloadCache.json
            // If it's been more than an hour since we last checked the ETag for a file,
            //  when accessing in-memory processed data we should revalidate the associated raw file
            // If a raw file needs to be validated, we do this by checking the file exists on disk still,
            //  and it's stored ETag matches against the remote file using a head request

            var localPath = Path.Combine(BaseFileDirectory, localRawFile);
            var remoteFileUri = new Uri(_getUrl(configuration.RawFiles[localRawFile]));

            if (!await DownloadFileIfInvalidAsync(remoteFileUri, localPath))
                throw new FileNotFoundException($"Failed to obtain raw file '{localRawFile}'", localPath);

            return await File.ReadAllTextAsync(localPath);
        }

        /// <summary>
        /// Make sure the local file is up to date, downloading it if needed.
        /// </summary>
        /// <returns>The ETag of the local file, or null if it isn't known</returns>
        public async Task<string> RefreshFileAsync(string remoteFile, string localFile)
        {
            var remoteUri = new Uri(_getUrl(remoteFile));
            var localPath = Path.Combine(BaseFileDirectory, localFile);

            await DownloadFileIfInvalidAsync(remoteUri, localPath);

            var cachedEtag = GetCachedEtag(localPath);
            return cachedEtag?.Url == remoteUri.AbsoluteUri ? cachedEtag.ETag : null;
        }

        public async Task<bool> IsFileValidAsync(string remoteFile, string localFile)
        {
            var remoteUri = new Uri(_getUrl(remoteFile));
            var localUri = Path.Combine(BaseFileDirectory, localFile);

            return await IsFileValidAsync(remoteUri, localUri);
        }

        /// <summary>
        /// A file is valid if it exists, was downloaded from remoteUri, and its etag has been checked within
        /// the last hour or matches the remote etag. If the remote can't be checked, the existing file stays valid.
        /// </summary>
        /// <returns></returns>
        public async Task<bool> IsFileValidAsync(Uri remoteUri, string localUri)
        {
            if (!HasUsableFile(remoteUri, localUri))
                return false;

            if (IsWaitingToRetry(remoteUri))
            {
                logger?.LogTrace("{remoteUri} failed recently, using the cached file {localUri}", remoteUri, localUri);
                return true;
            }

            // Get the etag from the cache
            var cachedEtag = GetCachedEtag(localUri);

            if (cachedEtag == null)
            {
                logger?.LogTrace("No etag found for {destinationUri.LocalPath}", localUri);
                return false;
            }
            logger?.LogTrace("etag for this file is {eTag}", cachedEtag);

            // Now, if we haven't checked in the last hour, check if the etag is valid.
            if (cachedEtag.LastChecked <= DateTime.UtcNow.AddHours(-1))
            {
                var remoteEtag = await GetRemoteEtagAsync(remoteUri);

                if (remoteEtag == null)
                {
                    logger?.LogWarning("Unable to check {remoteUri} for updates, using the cached file {localUri}", remoteUri, localUri);
                    return true;
                }

                var valid = string.Equals(cachedEtag.ETag, remoteEtag, StringComparison.Ordinal);
                logger?.LogTrace("File {destinationUri.LocalPath} etag valid: {valid}", localUri, valid);

                if (valid)
                {
                    cachedEtag.LastChecked = DateTime.UtcNow;
                    await SaveEtagDetailsToDiskAsync();
                }

                return valid;
            }

            logger?.LogTrace("File {destinationUri.LocalPath} exists and etag was checked recently.", localUri);
            return true;
        }

        private FileETag GetCachedEtag(string localUri)
            => _rawFileEtagCacheData.FirstOrDefault(e => e.Filename == localUri);

        /// <summary>
        /// Whether a local file exists that isn't known to be from a different URL
        /// </summary>
        private bool HasUsableFile(Uri remoteUri, string localUri)
        {
            var cachedEtag = GetCachedEtag(localUri);

            return File.Exists(localUri)
                && (cachedEtag == null || cachedEtag.Url == remoteUri.AbsoluteUri);
        }

        private bool IsWaitingToRetry(Uri remoteUri)
            => (retryTimes.TryGetValue(remoteUri.Host, out var hostRetry) && DateTime.UtcNow < hostRetry)
            || (retryTimes.TryGetValue(remoteUri.AbsoluteUri, out var urlRetry) && DateTime.UtcNow < urlRetry);

        /// <summary>
        /// Download the file if the local copy is missing or out of date. If the download fails, any existing copy is kept.
        /// </summary>
        /// <returns>TRUE if there is a local file to use</returns>
        internal async Task<bool> DownloadFileIfInvalidAsync(Uri remoteUri, string localUri)
        {
            // A file is invalid if:
            // - It does not exist
            // - The etag does not match
            // The etag should be checked every LastChecked + 1 hour.
            if(await IsFileValidAsync(remoteUri, localUri))
            {
                logger?.LogTrace("File {destinationUri.LocalPath} is valid, no download needed.", localUri);
                return true;
            }

            // If we've reached this point, the local file is either missing or invalid.
            var etag = await DownloadFileAsync(remoteUri, localUri);

            if (etag != null)
            {
                logger?.LogTrace("Successfully downloaded {sourceUri} to {destinationUri.LocalPath}", remoteUri, localUri);

                await UpdateRawFileDetailsAsync(localUri,
                    remoteUri,
                    etag,
                    File.GetLastWriteTimeUtc(localUri));
                return true;
            }

            if (HasUsableFile(remoteUri, localUri))
            {
                logger?.LogWarning("Unable to download {remoteUri}, using the cached file {localUri}", remoteUri, localUri);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Get the current etag of a remote file
        /// </summary>
        /// <returns>The etag, empty if the file doesn't have one, or null if the request failed</returns>
        private async Task<string> GetRemoteEtagAsync(Uri sourceUri)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, sourceUri);
                using var response = await downloadClient.SendAsync(request);
                response.EnsureSuccessStatusCode();

                var tag = response.Headers.ETag?.Tag ?? string.Empty;
                logger?.LogTrace("ETag for {sourceUri} is {ETag}", sourceUri, tag);

                return tag;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Error checking etag for {sourceUri}", sourceUri);
                DelayRetry(sourceUri, ex);
                return null;
            }
        }

        /// <summary>
        /// Use cached files for a while after a failed request. If the host couldn't be reached this affects all of
        /// its files, otherwise (e.g. an error response) only that URL.
        /// </summary>
        private void DelayRetry(Uri sourceUri, Exception exception)
        {
            var isUnreachable = exception is HttpRequestException { StatusCode: null } or TaskCanceledException;

            retryTimes[isUnreachable ? sourceUri.Host : sourceUri.AbsoluteUri] = DateTime.UtcNow + retryDelay;
        }

        /// <summary>
        /// Update the cache with an entry
        /// </summary>
        /// <param name="filename"></param>
        /// <param name="remoteUri">Where the file was downloaded from</param>
        /// <param name="eTag"></param>
        /// <param name="lastModified"></param>
        internal async Task UpdateRawFileDetailsAsync(string filename, Uri remoteUri, string eTag, DateTime lastModified)
        {
            var existing = GetCachedEtag(filename);

            if (existing != null)
            {
                existing.Url = remoteUri.AbsoluteUri;
                existing.ETag = eTag;
                existing.LastModified = lastModified;
                existing.LastChecked = DateTime.UtcNow;
            }
            else
            {
                _rawFileEtagCacheData.Add(new FileETag()
                {
                    Filename = filename,
                    Url = remoteUri.AbsoluteUri,
                    ETag = eTag,
                    LastModified = lastModified,
                    LastChecked = DateTime.UtcNow
                });
            }

            await SaveEtagDetailsToDiskAsync();
        }

        /// <summary>
        /// Load the cached etag data from file
        /// </summary>
        internal async Task<List<FileETag>> GetCacheDataAsync()
        {
            var results = new List<FileETag>();
            var cacheDataFile = Path.Combine(BaseFileDirectory, _rawFileCacheDataFile);

            if (File.Exists(cacheDataFile))
            {
                try
                {
                    var data = await File.ReadAllTextAsync(cacheDataFile).ConfigureAwait(false);

                    var deserialised = JsonSerializer.Deserialize<List<FileETag>>(data);

                    if (deserialised != null)
                        results = deserialised;
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // Without etags, files are downloaded again when next used
                    logger?.LogWarning(ex, "Unable to read {cacheDataFile}, ignoring it.", cacheDataFile);
                }
            }

            return results;
        }

        /// <summary>
        /// Save the cached etag data to file. Do this each time an update is made.
        /// </summary>
        internal async Task SaveEtagDetailsToDiskAsync()
        {
            Directory.CreateDirectory(BaseFileDirectory);

            var cacheDataFile = Path.Combine(BaseFileDirectory, _rawFileCacheDataFile);
            var dataString = JsonSerializer.Serialize(_rawFileEtagCacheData, new JsonSerializerOptions { WriteIndented = true });

            await File.WriteAllTextAsync(cacheDataFile, dataString);
        }

        /// <summary>
        /// Configures the base directory used for file operations.
        /// </summary>
        /// <param name="baseFileDirectory">The path to the directory that will be set as the base for file operations. Cannot be null.</param>
        public async Task ConfigureAsync(string baseFileDirectory)
        {
            BaseFileDirectory = baseFileDirectory;
            _rawFileEtagCacheData = await GetCacheDataAsync().ConfigureAwait(false);
        }

        public async Task DeleteAllFiles()
        {
            _rawFileEtagCacheData.Clear();
            await SaveEtagDetailsToDiskAsync();
            try
            {
                if (Directory.Exists(BaseFileDirectory))
                {
                    foreach (var file in Directory.GetFiles(BaseFileDirectory, $"*.{rawDataFileExtension}*")) // Including unfinished downloads
                    {
                        try 
                        { 
                            File.Delete(file); 
                        }
                        catch (Exception ex)
                        {
                            logger?.LogWarning(ex, "Failed to delete cache file {file}", file);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error clearing cache directory {BaseFileDirectory}", BaseFileDirectory);
            }
        }

        /// <summary>
        /// Download a file from sourceUri to destinationUri. An existing file is only replaced once the download completes.
        /// </summary>
        /// <returns>The etag of the downloaded file, or null if the download failed</returns>
        internal async Task<string> DownloadFileAsync(Uri sourceUri, string destinationFile)
        {
            var partialFile = $"{destinationFile}.{Guid.NewGuid():N}";

            try
            {
                Directory.CreateDirectory(BaseFileDirectory);

                using var response = await downloadClient.GetAsync(sourceUri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                using (var fs = new FileStream(partialFile, FileMode.CreateNew))
                {
                    await response.Content.CopyToAsync(fs);
                }

                File.Move(partialFile, destinationFile, overwrite: true);

                // Files without an etag get a unique one, so they're downloaded again when next checked
                return response.Headers.ETag?.Tag ?? Guid.NewGuid().ToString();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Unable to DownloadFileAsync [{sourceUri}] to [{destinationUri}]", sourceUri, destinationFile);
                DelayRetry(sourceUri, ex);

                if (File.Exists(partialFile))
                    File.Delete(partialFile);

                return null;
            }
        }

        /// <summary>
        /// Get the flag used PTR data for data extraction
        /// </summary>
        public bool UsePtrData { get => usePtrData; }
        public void SetUsePtrData(bool usePtrData) => this.usePtrData = usePtrData;

        /// <summary>
        /// Get the github branch name used for data extraction
        /// </summary>
        public string UseBranchName { get => useBranchName; }
        public void SetUseBranchName(string branchName) => useBranchName = branchName;
    }
}
