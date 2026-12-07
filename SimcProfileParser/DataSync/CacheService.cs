using Microsoft.Extensions.Logging;
using SimcProfileParser.Interfaces.DataSync;
using SimcProfileParser.Model.DataSync;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SimcProfileParser.DataSync
{

    internal class CacheService : ICacheService
    {
        /// <summary>
        /// The folder for the current branch and PTR setting
        /// </summary>
        public string BaseFileDirectory => GetCacheDirectory(UseBranchName, UsePtrData);

        protected List<CacheFileConfiguration> _registeredFiles = [];
        /// <summary>
        /// Parsed data, with the raw file versions it was generated from
        /// </summary>
        protected Dictionary<SimcParsedFileType, (object Data, string RawVersions)> _cachedFileData = [];
        protected readonly IRawDataExtractionService _rawDataExtractionService;
        protected readonly ILogger<CacheService> _logger;
        private readonly IRawFileService rawFileService;

        private readonly string parsedDataFileExtension = "json";

        /// <summary>
        /// Stores the <see cref="CacheFileConfiguration.ParserVersion"/> each parsed file was generated with,
        /// in the form of Local parsed file : Parser version
        /// </summary>
        internal const string ParsedFileVersionsFileName = "ParsedFileVersions.json";

        /// <summary>
        /// Stores the raw file versions each parsed file was generated from,
        /// in the form of Local parsed file : Raw file versions
        /// </summary>
        internal const string ParsedFileSourcesFileName = "ParsedFileSources.json";

        private readonly string _rootDirectory;
        /// <summary>
        /// The folder in use by the current read. Only changes while holding <see cref="_cacheLock"/>,
        /// so changing a setting during a read can't mix data.
        /// </summary>
        private string _activeDirectory;
        private readonly SemaphoreSlim _cacheLock = new(1, 1);

        public IReadOnlyCollection<CacheFileConfiguration> RegisteredFiles => new ReadOnlyCollection<CacheFileConfiguration>(_registeredFiles);

        public CacheService(IRawDataExtractionService rawDataExtractionService,
            ILogger<CacheService> logger,
            IRawFileService rawFileService,
            string rootDirectory = null)
        {
            _rootDirectory = rootDirectory ?? Path.Combine(
                Path.GetTempPath(), "SimcProfileParserData");

            _rawDataExtractionService = rawDataExtractionService;
            _logger = logger;
            this.rawFileService = rawFileService;
            UsePtrData = rawFileService.UsePtrData;
            UseBranchName = rawFileService.UseBranchName;
            ApplySettingsAsync().GetAwaiter().GetResult();

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemDataNew.json",
                ParsedFileType = SimcParsedFileType.ItemDataNew,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ItemData.raw", "item_data" },
                    { "ItemEffectData.raw", "item_effect" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemDataOld.json",
                ParsedFileType = SimcParsedFileType.ItemDataOld,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ItemData.raw", "item_data" },
                    { "ItemEffectData.raw", "item_effect" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "CombatRatingMultipliers.json",
                ParsedFileType = SimcParsedFileType.CombatRatingMultipliers,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ScaleData.raw", "sc_scale_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "StaminaMultipliers.json",
                ParsedFileType = SimcParsedFileType.StaminaMultipliers,
                // 2: fixed multipliers of 10 or more not being parsed
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ScaleData.raw", "sc_scale_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "RandomPropPoints.json",
                ParsedFileType = SimcParsedFileType.RandomPropPoints,
                RawFiles = new Dictionary<string, string>()
                {
                    { "RandomPropPoints.raw", "rand_prop_points" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "SpellData.json",
                ParsedFileType = SimcParsedFileType.SpellData,
                // 2: spell labels
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "SpellData.raw", "sc_spell_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemBonusData.json",
                ParsedFileType = SimcParsedFileType.ItemBonusData,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ItemBonusData.raw", "item_bonus" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "GemData.json",
                ParsedFileType = SimcParsedFileType.GemData,
                RawFiles = new Dictionary<string, string>()
                {
                    { "GemData.raw", "gem_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemEnchantData.json",
                ParsedFileType = SimcParsedFileType.ItemEnchantData,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ItemEnchantData.raw", "spell_item_enchantment" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "SpellScalingMultipliers.json",
                ParsedFileType = SimcParsedFileType.SpellScaleMultipliers,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ScaleData.raw", "sc_scale_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "CurveData.json",
                ParsedFileType = SimcParsedFileType.CurvePoints,
                RawFiles = new Dictionary<string, string>()
                {
                    { "CurveData.raw", "item_scaling" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "RppmData.json",
                ParsedFileType = SimcParsedFileType.RppmData,
                RawFiles = new Dictionary<string, string>()
                {
                    { "RppmData.raw", "real_ppm_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemEffectData.json",
                ParsedFileType = SimcParsedFileType.ItemEffectData,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ItemEffectData.raw", "item_effect" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "GameDataVersion.json",
                ParsedFileType = SimcParsedFileType.GameDataVersion,
                RawFiles = new Dictionary<string, string>()
                {
                    { "GameDataVersion.raw", "client_data_version" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "TraitData.json",
                ParsedFileType = SimcParsedFileType.TraitData,
                // 2: fixed parsing of the current trait_data_t layout, added trait definition effects
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "TraitData.raw", "trait_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemScalingConfigData.json",
                ParsedFileType = SimcParsedFileType.ItemScalingConfigData,
                // 2: also read the PTR data, whose array is named with a __ptr_ prefix
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "CurveData.raw", "item_scaling" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ItemOffsetCurveData.json",
                ParsedFileType = SimcParsedFileType.ItemOffsetCurveData,
                // 2: also read the PTR data, whose array is named with a __ptr_ prefix
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "CurveData.raw", "item_scaling" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ContentTuningData.json",
                ParsedFileType = SimcParsedFileType.ContentTuningData,
                // 2: also read the PTR data, whose array is named with a __ptr_ prefix
                ParserVersion = 2,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ContentTuning.raw", "content_tuning" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "ClassBaseStats.json",
                ParsedFileType = SimcParsedFileType.ClassBaseStats,
                RawFiles = new Dictionary<string, string>()
                {
                    // sc_extra_data.inc isn't generated, so lives in engine/dbc/ rather than engine/dbc/generated/
                    { "ExtraData.raw", "dbc/sc_extra_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "RaceBaseStats.json",
                ParsedFileType = SimcParsedFileType.RaceBaseStats,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ExtraData.raw", "dbc/sc_extra_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "BaseMana.json",
                ParsedFileType = SimcParsedFileType.BaseMana,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ScaleData.raw", "sc_scale_data" }
                }
            });

            RegisterFileConfiguration(new CacheFileConfiguration()
            {
                LocalParsedFile = "CombatRatings.json",
                ParsedFileType = SimcParsedFileType.CombatRatings,
                RawFiles = new Dictionary<string, string>()
                {
                    { "ScaleData.raw", "sc_scale_data" }
                }
            });
        }

        /// <summary>
        /// Get the parsed .json file contents deserialised into T, based on the provided file type.
        /// </summary>
        /// <typeparam name="T">Type to deserialise the json into</typeparam>
        /// <param name="fileType">Type of file to return data from</param>
        async Task<T> ICacheService.GetParsedFileContentsAsync<T>(SimcParsedFileType fileType)
        {
            var configuration = _registeredFiles.FirstOrDefault(f => f.ParsedFileType == fileType)
                ?? throw new ArgumentOutOfRangeException(nameof(fileType), "Supplied fileType has not been registered.");

            await _cacheLock.WaitAsync();
            try
            {
                await ApplySettingsAsync();

                var rawVersions = await RefreshRawFilesAsync(configuration);

                // First check if we already have the data loaded:
                if (_cachedFileData.TryGetValue(fileType, out var cached) && cached.RawVersions == rawVersions)
                {
                    if (cached.Data is T t)
                    {
                        return t;
                    }

                    try
                    {
                        return (T)Convert.ChangeType(cached.Data, typeof(T));
                    }
                    catch (InvalidCastException)
                    {
                        return default;
                    }
                }

                return await GetParsedFileContents<T>(configuration, rawVersions);
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        /// <summary>
        /// Switch to the folder for the current branch and PTR setting, if either has changed.
        /// </summary>
        async Task ApplySettingsAsync()
        {
            var branchName = UseBranchName;
            var usePtrData = UsePtrData;
            var directory = GetCacheDirectory(branchName, usePtrData);

            if (directory == _activeDirectory)
                return;

            _cachedFileData.Clear();
            rawFileService.SetUseBranchName(branchName);
            rawFileService.SetUsePtrData(usePtrData);
            await rawFileService.ConfigureAsync(directory).ConfigureAwait(false);
            _activeDirectory = directory;
        }

        string GetCacheDirectory(string branchName, bool usePtrData)
            => Path.Combine(_rootDirectory, GetBranchFolderName(branchName), usePtrData ? "ptr" : "live");

        /// <summary>
        /// Get a folder name for a branch that is valid on any OS and unique to that branch.
        /// </summary>
        internal static string GetBranchFolderName(string branchName)
        {
            branchName ??= string.Empty;

            if (Regex.IsMatch(branchName, @"^[a-z0-9_-]{1,50}\z") && !Regex.IsMatch(branchName, @"^(con|prn|aux|nul|com\d|lpt\d)\z"))
                return branchName;

            // Replacing characters could make two branches' names the same (as could ignoring case on Windows), so add a hash.
            // Branch names can't contain ~, so this can't match another branch's name either.
            var safeName = Regex.Replace(branchName.ToLowerInvariant(), "[^a-z0-9_-]", "-");
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(branchName)));

            return $"{safeName[..Math.Min(safeName.Length, 50)]}~{hash[..12]}";
        }

        /// <summary>
        /// Make sure the raw files for a configuration are up to date
        /// </summary>
        /// <returns>The versions of the raw files, which change when any of them do</returns>
        async Task<string> RefreshRawFilesAsync(CacheFileConfiguration configuration)
        {
            var versions = new List<string>();
            foreach (var rawFile in configuration.RawFiles)
            {
                versions.Add(await rawFileService.RefreshFileAsync(rawFile.Value, rawFile.Key));
            }

            return string.Join("|", versions);
        }

        /// <summary>
        /// For a given configuration, parse and load the .json file contents into T
        /// </summary>
        /// <returns></returns>
        async Task<T> GetParsedFileContents<T>(CacheFileConfiguration configuration, string rawVersions)
        {
            var localPath = Path.Combine(_activeDirectory, configuration.LocalParsedFile);

            // If the file doesn't exist, generate it.
            if (!File.Exists(localPath))
            {
                _logger?.LogTrace("File [{localPath}] does not exist, generating it...", localPath);
                await GenerateParsedFileAsync(configuration, rawVersions);
            }
            // If it was generated by an older version of the parser, regenerate it from the cached raw files.
            else if (await GetParsedFileVersionAsync(configuration.LocalParsedFile) != configuration.ParserVersion)
            {
                _logger?.LogTrace("File [{localPath}] was generated by an older parser version, regenerating it...", localPath);
                await GenerateParsedFileAsync(configuration, rawVersions);
            }
            // Raw files can be shared, so may have been updated since this file was generated.
            else if ((await ReadIndexAsync<string>(ParsedFileSourcesFileName)).GetValueOrDefault(configuration.LocalParsedFile) != rawVersions)
            {
                _logger?.LogTrace("File [{localPath}] was generated from different raw files, regenerating it...", localPath);
                await GenerateParsedFileAsync(configuration, rawVersions);
            }

            var fileText = await File.ReadAllTextAsync(localPath);

            var deserialisedData = JsonSerializer.Deserialize<T>(fileText)
                ?? throw new InvalidDataException($"Failed to deserialize {configuration.LocalParsedFile} to {typeof(T).Name}.");

            _cachedFileData[configuration.ParsedFileType] = (deserialisedData, rawVersions);

            return deserialisedData;
        }

        /// <summary>
        /// Generates a parsed .json file for the specified configuration by calling the RawDataExtractionService
        /// </summary>
        async Task GenerateParsedFileAsync(CacheFileConfiguration configuration, string rawVersions)
        {
            // Gather together all the raw data the extraction service needs to run its process
            var rawData = new Dictionary<string, string>();
            foreach (var rawFile in configuration.RawFiles)
            {
                var data = await rawFileService.GetFileContentsAsync(configuration, rawFile.Key);
                rawData.Add(rawFile.Key, data);
            }

            // Generate the parsed .json file
            var parsedData = _rawDataExtractionService.GenerateData(configuration.ParsedFileType, rawData);
            var localPath = Path.Combine(_activeDirectory, configuration.LocalParsedFile);

            _logger?.LogTrace("Saving parsed json data for [{configuration.ParsedFileType}] to [{localPath}]", configuration.ParsedFileType, localPath);
            await File.WriteAllTextAsync(localPath, JsonSerializer.Serialize(parsedData));
            await UpdateIndexAsync(ParsedFileVersionsFileName, configuration.LocalParsedFile, configuration.ParserVersion);
            await UpdateIndexAsync(ParsedFileSourcesFileName, configuration.LocalParsedFile, rawVersions);
        }

        /// <summary>
        /// Get the parser version a parsed file was generated with.
        /// Files with no recorded version were generated before versioning was added, so are treated as version 1.
        /// </summary>
        async Task<int> GetParsedFileVersionAsync(string localParsedFile)
        {
            var versions = await ReadIndexAsync<int>(ParsedFileVersionsFileName);
            return versions.TryGetValue(localParsedFile, out var version) ? version : 1;
        }

        /// <summary>
        /// Update a parsed file's entry in <see cref="ParsedFileVersionsFileName"/> or <see cref="ParsedFileSourcesFileName"/>
        /// </summary>
        async Task UpdateIndexAsync<T>(string indexFileName, string localParsedFile, T value)
        {
            var index = await ReadIndexAsync<T>(indexFileName);
            index[localParsedFile] = value;
            await File.WriteAllTextAsync(Path.Combine(_activeDirectory, indexFileName), JsonSerializer.Serialize(index));
        }

        async Task<Dictionary<string, T>> ReadIndexAsync<T>(string indexFileName)
        {
            var path = Path.Combine(_activeDirectory, indexFileName);
            if (!File.Exists(path))
                return [];

            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, T>>(await File.ReadAllTextAsync(path)) ?? [];
            }
            catch (JsonException ex)
            {
                // A corrupt file is treated as having no entries, so parsed files are regenerated if needed
                _logger?.LogWarning(ex, "Unable to read {path}, ignoring it.", path);
                return [];
            }
        }

        void RegisterFileConfiguration(CacheFileConfiguration configuration)
        {
            var exists = _registeredFiles
                .FirstOrDefault(f => f.ParsedFileType == configuration.ParsedFileType);

            if (exists != null)
            {
                _registeredFiles.Remove(exists);
            }

            _registeredFiles.Add(configuration);
        }

        /// <summary>
        /// Get the flag used PTR data for data extraction
        /// </summary>
        public bool UsePtrData { get; private set; }
        public void SetUsePtrData(bool usePtrData) => UsePtrData = usePtrData;

        /// <summary>
        /// Get the github branch name used for data extraction
        /// </summary>
        public string UseBranchName { get; private set; }
        public void SetUseBranchName(string branchName) => UseBranchName = branchName;

        public async Task ClearCacheAsync()
        {
            await _cacheLock.WaitAsync();
            try
            {
                await ApplySettingsAsync();

                // Clear in-memory caches
                _cachedFileData.Clear();

                // Clear on-disk cache
                if (Directory.Exists(_activeDirectory))
                {
                    foreach (var file in Directory.GetFiles(_activeDirectory, $"*.{parsedDataFileExtension}"))
                    {
                        try
                        {
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(ex, "Failed to delete cache file {file}", file);
                        }
                    }
                }

                // Clear raw file cache
                await rawFileService.DeleteAllFiles();
            }
            finally
            {
                _cacheLock.Release();
            }
        }
    }
}
