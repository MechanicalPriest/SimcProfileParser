using Microsoft.Extensions.Logging;
using NUnit.Framework;
using SimcProfileParser.DataSync;
using SimcProfileParser.Interfaces.DataSync;
using SimcProfileParser.Model.DataSync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimcProfileParser.Tests.DataSync
{
    /// <summary>
    /// Tests that each branch and PTR setting's data is cached separately and kept up to date. These use a fake remote
    /// and their own cache folder, so don't need the network. A new service is the same as a new process.
    /// </summary>
    [TestFixture]
    public class CacheSeparationTests
    {
        private string _rootDirectory;
        private FakeRemote _remote;
        private ListLogger<RawFileService> _logger;

        [SetUp]
        public void Init()
        {
            _rootDirectory = Path.Combine(Path.GetTempPath(), "CacheSeparationTest_" + Guid.NewGuid());
            _remote = new FakeRemote();
            _logger = new ListLogger<RawFileService>();
        }

        [TearDown]
        public void Cleanup()
        {
            _remote.Dispose();
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, true);
        }

        private ICacheService CreateService(bool usePtrData = false)
        {
            var service = new CacheService(new RawTextExtractionService(), null,
                new RawFileService(_logger, new HttpClient(_remote, disposeHandler: false)), _rootDirectory);
            service.SetUsePtrData(usePtrData);
            return service;
        }

        private static Task<string> ReadAsync(ICacheService service, SimcParsedFileType type = SimcParsedFileType.GameDataVersion)
            => service.GetParsedFileContentsAsync<string>(type);

        /// <summary>
        /// Make the cached files due an ETag check
        /// </summary>
        private static void ExpireEtags(ICacheService service)
        {
            var path = Path.Combine(service.BaseFileDirectory, "FileDownloadCache.json");
            var etags = JsonSerializer.Deserialize<List<FileETag>>(File.ReadAllText(path));
            etags.ForEach(e => e.LastChecked = DateTime.UtcNow.AddHours(-2));
            File.WriteAllText(path, JsonSerializer.Serialize(etags));
        }

        [Test]
        public async Task Live_Then_Ptr_Then_Live_In_New_Services()
        {
            foreach (var usePtrData in new[] { false, true, false, true })
            {
                var service = CreateService(usePtrData);
                var suffix = usePtrData ? "_ptr" : "";

                Assert.That(await ReadAsync(service), Is.EqualTo($"midnight/client_data_version{suffix} v1"));
                Assert.That(await ReadAsync(service, SimcParsedFileType.SpellData), Is.EqualTo($"midnight/sc_spell_data{suffix} v1"));
                Assert.That(await ReadAsync(service), Is.EqualTo($"midnight/client_data_version{suffix} v1"));
            }

            Assert.That(_remote.Requests, Has.Count.EqualTo(4), "Each file should only be downloaded once");
        }

        [Test]
        public async Task Switching_Settings_On_One_Service()
        {
            var service = CreateService();
            var settings = new[] { ("midnight", false), ("midnight", true), ("thewarwithin", true), ("thewarwithin", false) };

            // The second time through should only use files that are already there
            foreach (var (branch, usePtrData) in settings.Concat(settings))
            {
                var requests = _remote.Requests.Count;
                service.SetUseBranchName(branch);
                service.SetUsePtrData(usePtrData);
                Assert.That(_remote.Requests, Has.Count.EqualTo(requests), "Changing settings shouldn't send requests");

                Assert.That(await ReadAsync(service), Is.EqualTo($"{branch}/client_data_version{(usePtrData ? "_ptr" : "")} v1"));
            }

            Assert.That(_remote.Requests, Has.Count.EqualTo(settings.Length));
        }

        [Test]
        public async Task Switching_During_A_Read_Does_Not_Mix_Data()
        {
            var service = CreateService();
            var gate = new TaskCompletionSource();
            _remote.Gate = gate.Task;

            var liveRead = ReadAsync(service);
            service.SetUsePtrData(true);
            var ptrRead = ReadAsync(service);
            gate.SetResult();

            Assert.That(await liveRead, Is.EqualTo("midnight/client_data_version v1"));
            Assert.That(await ptrRead, Is.EqualTo("midnight/client_data_version_ptr v1"));
            Assert.That(await ReadAsync(CreateService()), Is.EqualTo("midnight/client_data_version v1"));
        }

        [Test]
        public async Task First_Read_Replaces_Stale_Data()
        {
            var service = CreateService();
            await ReadAsync(service);
            _remote.Version = "v2";

            Assert.That(await ReadAsync(CreateService()), Does.EndWith("v1"), "Checked within the last hour");

            ExpireEtags(service);
            Assert.That(await ReadAsync(CreateService()), Does.EndWith("v2"));
        }

        [Test]
        public async Task Updated_Raw_File_Updates_Every_Type_Using_It()
        {
            // These are both parsed from ScaleData.raw
            var types = new[] { SimcParsedFileType.BaseMana, SimcParsedFileType.CombatRatings };
            var service = CreateService();
            foreach (var type in types)
                await ReadAsync(service, type);

            _remote.Version = "v2";
            ExpireEtags(service);
            service = CreateService();

            foreach (var type in types)
                Assert.That(await ReadAsync(service, type), Does.EndWith("v2"), type.ToString());
        }

        [Test]
        public async Task Unreachable_Remote_Uses_Cached_Files()
        {
            var service = CreateService();
            await ReadAsync(service);
            ExpireEtags(service);
            _remote.Version = "v2";
            _remote.IsUnreachable = true;
            _remote.Requests.Clear();

            var offlineService = CreateService();
            for (var i = 0; i < 3; i++)
                Assert.That(await ReadAsync(offlineService), Does.EndWith("v1"));

            Assert.That(_logger.Levels, Does.Contain(LogLevel.Warning));
            Assert.That(_remote.Requests, Has.Count.EqualTo(1), "Reads shouldn't each wait for a failing request");

            _remote.IsUnreachable = false;
            Assert.That(await ReadAsync(CreateService()), Does.EndWith("v2"));
        }

        [Test]
        public async Task Failed_Download_Keeps_Cached_Files()
        {
            var service = CreateService();
            await ReadAsync(service);
            ExpireEtags(service);
            _remote.Version = "v2";
            _remote.FailDownloads = true;

            // The ETag check finds an update, but it can't be downloaded
            Assert.That(await ReadAsync(CreateService()), Does.EndWith("v1"));
            Assert.That(_logger.Levels, Does.Contain(LogLevel.Warning));
            Assert.That(File.Exists(Path.Combine(service.BaseFileDirectory, "GameDataVersion.raw")), Is.True);

            _remote.FailDownloads = false;
            Assert.That(await ReadAsync(CreateService()), Does.EndWith("v2"));
        }

        [Test]
        public async Task Unreachable_Remote_Does_Not_Use_Other_Settings_Files()
        {
            await ReadAsync(CreateService());
            _remote.IsUnreachable = true;

            await Assert.ThrowsAsync<FileNotFoundException>(async () => await ReadAsync(CreateService(usePtrData: true)));
        }

        [Test]
        public async Task Raw_File_From_Another_Url_Is_Not_Valid()
        {
            var service = new RawFileService(_logger, new HttpClient(_remote, disposeHandler: false));
            await service.ConfigureAsync(_rootDirectory);
            await service.RefreshFileAsync("sc_scale_data", "ScaleData.raw");
            Assert.That(await service.IsFileValidAsync("sc_scale_data", "ScaleData.raw"), Is.True);

            service.SetUsePtrData(true);

            Assert.That(await service.IsFileValidAsync("sc_scale_data", "ScaleData.raw"), Is.False);
        }

        [Test]
        public async Task ClearCache_Only_Clears_Current_Settings()
        {
            var service = CreateService();
            await ReadAsync(service);
            var liveFile = Path.Combine(service.BaseFileDirectory, "GameDataVersion.raw");
            service.SetUsePtrData(true);
            await ReadAsync(service);
            var ptrFile = Path.Combine(service.BaseFileDirectory, "GameDataVersion.raw");

            await service.ClearCacheAsync();

            Assert.That(File.Exists(ptrFile), Is.False);
            Assert.That(File.Exists(liveFile), Is.True);
        }

        [Test]
        public void Cache_Folder_Is_Named_After_Settings()
        {
            var service = CreateService();
            Assert.That(service.BaseFileDirectory, Is.EqualTo(Path.Combine(_rootDirectory, "midnight", "live")));

            service.SetUsePtrData(true);
            service.SetUseBranchName("bfa-dev");
            Assert.That(service.BaseFileDirectory, Is.EqualTo(Path.Combine(_rootDirectory, "bfa-dev", "ptr")));
        }

        [Test]
        public void Branch_Folder_Names_Are_Safe_And_Unique()
        {
            var branches = new[] { "midnight", "Midnight", "feature/a", "feature-a", "feature\\a", "..", ".", "con", "a.", "a",
                "", "a:b", new string('a', 300), new string('a', 301) };

            var names = branches.Select(CacheService.GetBranchFolderName).ToList();

            Assert.That(names, Has.All.Match("^[a-z0-9_~-]{1,63}$"));
            Assert.That(names, Is.Unique);
            Assert.That(names, Does.Not.Contain("con"));
        }

        /// <summary>
        /// Returns the raw text as the parsed data
        /// </summary>
        private class RawTextExtractionService : IRawDataExtractionService
        {
            public object GenerateData(SimcParsedFileType fileType, Dictionary<string, string> incomingRawData)
                => string.Join(",", incomingRawData.Values);
        }

        /// <summary>
        /// Serves files containing their own branch, name and version, e.g. "midnight/sc_spell_data_ptr v1"
        /// </summary>
        private class FakeRemote : HttpMessageHandler
        {
            public string Version { get; set; } = "v1";
            public bool IsUnreachable { get; set; }
            public bool FailDownloads { get; set; }
            public Task Gate { get; set; } = Task.CompletedTask;
            public List<string> Requests { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add($"{request.Method} {request.RequestUri}");
                await Gate;

                if (IsUnreachable)
                    throw new HttpRequestException("Unreachable");
                if (FailDownloads && request.Method == HttpMethod.Get)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                var branch = request.RequestUri.Segments[3].TrimEnd('/');
                var file = Path.GetFileNameWithoutExtension(request.RequestUri.AbsolutePath);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{branch}/{file} {Version}") };
                response.Headers.ETag = new EntityTagHeaderValue($"\"{Version}\"");
                return response;
            }
        }

        private class ListLogger<T> : ILogger<T>
        {
            public List<LogLevel> Levels { get; } = [];

            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => Levels.Add(logLevel);
        }
    }
}
