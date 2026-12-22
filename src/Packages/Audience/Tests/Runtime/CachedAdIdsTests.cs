using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class CachedAdIdsTests
    {
        private string _testDir;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private AudienceConfig MakeConfig(ConsentLevel consent) => new AudienceConfig
        {
            PublishableKey = "pk_imapik-test-key1",
            Consent = consent,
            PersistentDataPath = _testDir,
            FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
            FlushSize = TestDefaults.FlushSize,
            HttpHandler = new KeepOnDiskHandler(),
        };

        // Returns 503 so the transport keeps files on disk for inspection.
        private class KeepOnDiskHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        private string[] CachedFiles => new[]
        {
            AudiencePaths.GAIDFile(_testDir),
            AudiencePaths.InstallReferrerFile(_testDir),
            AudiencePaths.AttStatusFile(_testDir),
        };

        private string[] AdIdFiles => new[]
        {
            AudiencePaths.GAIDFile(_testDir),
            AudiencePaths.InstallReferrerFile(_testDir),
        };

        private string[] KeptFiles => new[]
        {
            AudiencePaths.InstallReferrerSentFile(_testDir),
            AudiencePaths.AppVersionFile(_testDir),
        };

        // What the Unity layer and earlier runs leave in the SDK folder.
        private void CreateCacheFiles()
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            foreach (var path in CachedFiles.Concat(KeptFiles))
                File.WriteAllText(path, "0");
        }

        private void AssertExist(string[] paths, string because)
        {
            foreach (var path in paths)
                Assert.IsTrue(File.Exists(path), $"{Path.GetFileName(path)} should still exist {because}");
        }

        private void AssertGone(string[] paths, string because)
        {
            foreach (var path in paths)
                Assert.IsFalse(File.Exists(path), $"{Path.GetFileName(path)} should be deleted {because}");
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.None)]
        public void DeleteForLevel_ReturnsTrue_WhenTheFilesAreDeletedOrAbsent(ConsentLevel level)
        {
            Assert.IsTrue(CachedAdIds.DeleteForLevel(_testDir, level), "nothing on disk");

            CreateCacheFiles();
            File.WriteAllText(AudiencePaths.GAIDFile(_testDir) + ".tmp", "0");

            Assert.IsTrue(CachedAdIds.DeleteForLevel(_testDir, level));
            AssertGone(AdIdFiles, "after DeleteForLevel");
        }

        [TestCase("gaid", ConsentLevel.Anonymous)]
        [TestCase("gaid.tmp", ConsentLevel.Anonymous)]
        [TestCase("install_referrer", ConsentLevel.Anonymous)]
        [TestCase("install_referrer.tmp", ConsentLevel.Anonymous)]
        [TestCase("att_status", ConsentLevel.None)]
        public void DeleteForLevel_ReturnsFalse_WhenAFileCannotBeDeleted(string name, ConsentLevel level)
        {
            // A folder where the file should be: File.Delete refuses it on every platform.
            Directory.CreateDirectory(Path.Combine(AudiencePaths.AudienceDir(_testDir), name));

            Assert.IsFalse(CachedAdIds.DeleteForLevel(_testDir, level));
        }

        // Which cached files an erase hides

        [Test]
        public void IsHiddenByErase_WithoutAMarker_IsFalse()
        {
            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "install_referrer"));
        }

        [Test]
        public void IsHiddenByErase_ForAListedFile_IsTrue_AndOnlyForThatFile()
        {
            var marker = new EraseMarker();
            marker.AdIdFiles.Add("gaid");
            EraseMarker.Save(_testDir, marker);

            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "install_referrer"));
            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "gaid.tmp"), "listed by name, not by prefix");
        }

        [Test]
        public void IsHiddenByErase_WhileTheMarkerIsUnknown_IsTrueForEveryFile()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Unknown = true });

            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "install_referrer"));
        }

        [Test]
        public void IsHiddenByErase_WithACorruptMarker_IsTrue()
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(AudiencePaths.ErasePendingFile(_testDir), "garbage");

            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
        }

        [Test]
        public void IsHiddenByErase_IgnoresEntriesForOtherKindsOfFile()
        {
            var marker = new EraseMarker { Identity = true };
            marker.QueueFiles.Add("1_a.json");
            EraseMarker.Save(_testDir, marker);

            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
        }

        [Test]
        public void IsHiddenByErase_WhenTheListCouldNotBeSaved_IsStillTrue()
        {
            // A folder where the marker's temporary file goes: nothing can be saved, on any platform.
            Directory.CreateDirectory(AudiencePaths.ErasePendingFile(_testDir) + ".tmp");
            var marker = new EraseMarker();
            marker.AdIdFiles.Add("install_referrer");

            Assert.IsFalse(EraseMarker.Save(_testDir, marker), "precondition: the list is not on disk");

            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "install_referrer"));
            Assert.IsFalse(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
        }

        [Test]
        public void DeleteForLevel_IgnoresTheAttStatusBelowNone()
        {
            Directory.CreateDirectory(AudiencePaths.AttStatusFile(_testDir));

            Assert.IsTrue(CachedAdIds.DeleteForLevel(_testDir, ConsentLevel.Anonymous),
                "the ATT status is kept until None, so a stuck one is not a failure");
        }

        [Test]
        public void DeleteForLevel_NamesTheFilesItCouldNotDelete()
        {
            // A folder where the file should be: File.Delete refuses it on every platform.
            Directory.CreateDirectory(AudiencePaths.GAIDFile(_testDir));
            Directory.CreateDirectory(AudiencePaths.InstallReferrerFile(_testDir) + ".tmp");
            var survivors = new EraseMarker();

            Assert.IsFalse(CachedAdIds.DeleteForLevel(_testDir, ConsentLevel.None, survivors));

            CollectionAssert.AreEquivalent(new[] { "gaid", "install_referrer.tmp" }, survivors.AdIdFiles);
            Assert.IsEmpty(survivors.QueueFiles);
            Assert.IsFalse(survivors.Identity);
        }

        [Test]
        public void DeleteNamed_DeletesOnlyTheNamedFiles()
        {
            CreateCacheFiles();
            var survivors = new EraseMarker();

            Assert.IsTrue(CachedAdIds.DeleteNamed(_testDir, new[] { "gaid", "missing_is_not_ours" }, survivors));

            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir)));
            Assert.IsTrue(File.Exists(AudiencePaths.InstallReferrerFile(_testDir)), "not named, so kept");
            Assert.IsTrue(survivors.IsEmpty);
        }

        [Test]
        public void DeleteNamed_NeverDeletesAFileThatIsNotACachedId()
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(AudiencePaths.ConsentFile(_testDir), "1");

            CachedAdIds.DeleteNamed(_testDir, new[] { "consent", "../consent" }, new EraseMarker());

            Assert.IsTrue(File.Exists(AudiencePaths.ConsentFile(_testDir)));
        }

        [Test]
        public void DeleteNamed_NamesTheFilesItCouldNotDelete()
        {
            Directory.CreateDirectory(AudiencePaths.GAIDFile(_testDir));
            var survivors = new EraseMarker();

            Assert.IsFalse(CachedAdIds.DeleteNamed(_testDir, new[] { "gaid" }, survivors));

            CollectionAssert.AreEqual(new[] { "gaid" }, survivors.AdIdFiles.ToArray());
        }

        [Test]
        public void SetConsent_None_DeletesTheCachedIds_AndKeepsTheRest()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));
            CreateCacheFiles();

            ImmutableAudience.SetConsent(ConsentLevel.None);

            AssertGone(CachedFiles, "after SetConsent(None)");
            AssertExist(KeptFiles, "after SetConsent(None)");
            Assert.AreEqual(ConsentLevel.None, ConsentStore.Load(_testDir));
        }

        // Leaving Full deletes the ad id files. The ATT status is not an ad id, so it stays until None.
        [Test]
        public void SetConsent_FullToAnonymous_DeletesTheAdIdFiles_ButNotTheAttStatusOrTheQueue()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));
            ImmutableAudience.Track("queued_at_full");
            ImmutableAudience.FlushQueueToDiskForTesting();
            var queued = Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json");
            var queuedText = queued.Select(File.ReadAllText).ToArray();
            CreateCacheFiles();

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            AssertGone(AdIdFiles, "after Full to Anonymous");
            AssertExist(new[] { AudiencePaths.AttStatusFile(_testDir) }, "after Full to Anonymous");
            AssertExist(KeptFiles, "after Full to Anonymous");
            Assert.IsNotEmpty(queuedText);
            CollectionAssert.IsSubsetOf(queuedText,
                Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json").Select(File.ReadAllText).ToArray(),
                "queued events are untouched by a downgrade");
        }

        [Test]
        public void SetConsent_AnonymousToFull_DeletesNothing()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous));
            CreateCacheFiles();

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            AssertExist(CachedFiles, "after Anonymous to Full");
        }

        [Test]
        public void SetConsent_NoneToAnonymous_DeletesNothing()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            CreateCacheFiles();

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            AssertExist(CachedFiles, "when consent is raised");
        }

        [Test]
        public void Init_WithPersistedAnonymous_DeletesLeftoverAdIdFiles_EvenWhenConfigSaysFull()
        {
            ConsentStore.Save(_testDir, ConsentLevel.Anonymous);
            CreateCacheFiles();

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));

            AssertGone(AdIdFiles, "at Init when the saved consent is Anonymous");
            AssertExist(new[] { AudiencePaths.AttStatusFile(_testDir) }, "at Init when the saved consent is Anonymous");
            AssertExist(KeptFiles, "at Init when the saved consent is Anonymous");
        }

        [Test]
        public void Init_WithPersistedFull_DeletesNothing()
        {
            ConsentStore.Save(_testDir, ConsentLevel.Full);
            CreateCacheFiles();

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous));

            AssertExist(CachedFiles, "at Init when the saved consent is Full");
        }

        [Test]
        public void Init_WithOnlyTheConfigBelowFull_DeletesNothing()
        {
            CreateCacheFiles();

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous));

            AssertExist(CachedFiles, "when no consent was ever saved");
        }

        [Test]
        public void Init_WithPersistedNone_DeletesLeftovers_EvenWhenConfigSaysFull()
        {
            ConsentStore.Save(_testDir, ConsentLevel.None);
            CreateCacheFiles();

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));

            AssertGone(CachedFiles, "at Init when the saved consent is None");
            AssertExist(KeptFiles, "at Init when the saved consent is None");
        }

        [Test]
        public void Init_WithPersistedNone_DoesNotPurgeQueuedEvents()
        {
            ConsentStore.Save(_testDir, ConsentLevel.None);
            new DiskStore(_testDir).Write("{\"type\":\"track\",\"eventName\":\"queued_before_withdrawal\"}");

            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            Assert.AreEqual(1, Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json").Length);
        }

        // Many games call Init with None and SetConsent once their consent screen has
        // loaded. That is not a withdrawal, so nothing is deleted.
        [TestCase(true)]
        [TestCase(false)]
        public void Init_WithConfigNone_DeletesNothing_UnlessNoneWasPersisted(bool fullWasPersisted)
        {
            if (fullWasPersisted) ConsentStore.Save(_testDir, ConsentLevel.Full);
            CreateCacheFiles();

            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            AssertExist(CachedFiles, "when only the config says None");
        }

        [TestCase(null, true)]
        [TestCase(ConsentLevel.None, false)]
        [TestCase(ConsentLevel.Anonymous, false)]
        [TestCase(ConsentLevel.Full, true)]
        public void WriteIfConsented_WritesOnlyWhenNoLevelWasSavedOrItIsFull(ConsentLevel? saved, bool expectWrite)
        {
            if (saved.HasValue) ConsentStore.Save(_testDir, saved.Value);
            var wrote = false;

            CachedAdIds.WriteIfConsented(_testDir, () => wrote = true);

            Assert.AreEqual(expectWrite, wrote);
        }

        // A fetch that started at Full and finishes after consent drops must not leave its file behind.
        [TestCase(ConsentLevel.None)]
        [TestCase(ConsentLevel.Anonymous)]
        public void SetConsent_Downgrade_WaitsForAWriteInProgress_ThenDeletesItsFile(ConsentLevel downgradeTo)
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            var gaid = AudiencePaths.GAIDFile(_testDir);
            using var writing = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();

            var write = Task.Run(() => CachedAdIds.WriteIfConsented(_testDir, () =>
            {
                writing.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                File.WriteAllText(gaid, "late-gaid");
            }));
            Assert.IsTrue(writing.Wait(TimeSpan.FromSeconds(5)));

            var withdraw = Task.Run(() => ImmutableAudience.SetConsent(downgradeTo));
            // The level is saved just before the delete that has to wait for the write.
            SpinWait.SpinUntil(() => ConsentStore.Load(_testDir) == downgradeTo, TimeSpan.FromSeconds(5));
            Thread.Sleep(100);
            release.Set();

            Assert.IsTrue(Task.WaitAll(new[] { write, withdraw }, TimeSpan.FromSeconds(5)));
            Assert.IsFalse(File.Exists(gaid));
        }

        [Test]
        public void SetConsent_None_WhenAFileCannotBeDeleted_WarnsAndStillDeletesTheRest()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full));
            CreateCacheFiles();
            // A directory where a file belongs cannot be deleted with File.Delete.
            File.Delete(AudiencePaths.GAIDFile(_testDir));
            Directory.CreateDirectory(AudiencePaths.GAIDFile(_testDir));

            var lines = new ConcurrentQueue<string>();
            Log.Writer = lines.Enqueue;
            try
            {
                Assert.DoesNotThrow(() => ImmutableAudience.SetConsent(ConsentLevel.None));
            }
            finally { Log.Writer = null; }

            Assert.AreEqual(ConsentLevel.None, ImmutableAudience.CurrentConsent);
            Assert.IsFalse(File.Exists(AudiencePaths.InstallReferrerFile(_testDir)));
            Assert.IsFalse(File.Exists(AudiencePaths.AttStatusFile(_testDir)));
            StringAssert.Contains("gaid", lines.Single(l => l.Contains("WARN")));
        }
    }
}
