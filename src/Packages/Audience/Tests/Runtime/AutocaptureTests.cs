using System.Collections.Generic;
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
    internal class AutocaptureTests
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
            ImmutableAudience.LaunchContextProvider = null;
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private AudienceConfig MakeConfig(ConsentLevel consent = ConsentLevel.Anonymous) => new AudienceConfig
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

        private List<string> Blobs(string eventName)
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var queueDir = AudiencePaths.QueueDir(_testDir);
            if (!Directory.Exists(queueDir)) return new List<string>();
            return Directory.GetFiles(queueDir, "*.json")
                .Select(File.ReadAllText)
                .Where(b => b.Contains($"\"{eventName}\""))
                .ToList();
        }

        private List<string> SceneLoadedBlobs() => Blobs("scene_loaded");

        private static void UseVersion(string version) =>
            ImmutableAudience.LaunchContextProvider = () => new Dictionary<string, object> { ["version"] = version };

        private string SavedVersion() => File.ReadAllText(AudiencePaths.AppVersionFile(_testDir));

        [TestCase(false, "single")]
        [TestCase(true, "additive")]
        public void OnSceneLoaded_Anonymous_QueuesEventWithNameAndMode(bool additive, string mode)
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnSceneLoaded("Level1", additive);

            var blob = SceneLoadedBlobs().Single();
            StringAssert.Contains("Level1", blob);
            StringAssert.Contains(mode, blob);
        }

        [Test]
        public void OnSceneLoaded_WithDebugOn_LogsTheCapturedEvent()
        {
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var priorWriter = Log.Writer;
            Log.Writer = lines.Enqueue;
            try
            {
                var config = MakeConfig();
                config.Debug = true;
                ImmutableAudience.Init(config);

                ImmutableAudience.OnSceneLoaded("Level1", additive: false);

                Assert.IsTrue(lines.Any(l => l.Contains("scene_loaded") && l.Contains("scene_name=Level1")));
            }
            finally
            {
                Log.Writer = priorWriter;
                Log.Enabled = false;
            }
        }

        [Test]
        public void OnSceneLoaded_ConsentNone_CapturesNothing()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.OnSceneLoaded("Level1", additive: false);

            Assert.IsEmpty(SceneLoadedBlobs());
        }

        [Test]
        public void OnSceneLoaded_ConsentDroppedToNone_StopsCapturing()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.SetConsent(ConsentLevel.None);

            ImmutableAudience.OnSceneLoaded("Level1", additive: false);

            Assert.IsEmpty(SceneLoadedBlobs());
        }

        [Test]
        public void OnSceneLoaded_SwitchedOff_CapturesNothing()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.Enabled = false;
            ImmutableAudience.Init(config);

            ImmutableAudience.OnSceneLoaded("Level1", additive: false);

            Assert.IsEmpty(SceneLoadedBlobs());
        }

        [Test]
        public void OnSceneLoaded_StopsAtTheDefaultCap()
        {
            ImmutableAudience.Init(MakeConfig());

            for (var i = 0; i < Constants.DefaultAutocapturePerSession + 10; i++)
                ImmutableAudience.OnSceneLoaded($"Scene{i}", additive: false);

            Assert.AreEqual(Constants.DefaultAutocapturePerSession, SceneLoadedBlobs().Count);
        }

        [Test]
        public void OnSceneLoaded_NewSessionStartsAFreshCap()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.MaxEventsPerSession = 1;
            ImmutableAudience.Init(config);
            ImmutableAudience.OnSceneLoaded("A", additive: false);
            ImmutableAudience.OnSceneLoaded("B", additive: false);

            // Dropping to None ends the session; upgrading starts a new one.
            ImmutableAudience.SetConsent(ConsentLevel.None);
            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneLoaded("C", additive: false);

            Assert.AreEqual(2, SceneLoadedBlobs().Count);
        }

        [Test]
        public void OnSceneLoaded_ReportsThePreviousScreen_EvenForScenesLoadedBeforeInit()
        {
            ImmutableAudience.OnSceneLoaded("Boot", additive: false);
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnSceneLoaded("Menu", additive: false);
            ImmutableAudience.OnSceneLoaded("Level", additive: false);

            var blobs = SceneLoadedBlobs();
            Assert.AreEqual(2, blobs.Count, "Boot loaded before Init and is not reported");
            Assert.IsTrue(blobs.Any(b => b.Contains("\"scene_name\":\"Menu\"") && b.Contains("\"previous_scene_name\":\"Boot\"")));
            Assert.IsTrue(blobs.Any(b => b.Contains("\"scene_name\":\"Level\"") && b.Contains("\"previous_scene_name\":\"Menu\"")));
        }

        [Test]
        public void OnSceneLoaded_FirstScreenHasNoPreviousScene()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnSceneLoaded("Menu", additive: false);

            StringAssert.DoesNotContain("previous_scene_name", SceneLoadedBlobs().Single());
        }

        [Test]
        public void OnSceneUnloaded_ReportsAClosedAdditiveScene_ButNotAReplacedSingleScene()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.OnSceneLoaded("Menu", additive: false, handle: 1);
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);

            ImmutableAudience.OnSceneUnloaded(handle: 2);
            ImmutableAudience.OnSceneUnloaded(handle: 1);

            var unloads = Blobs("scene_unloaded");
            StringAssert.Contains("\"scene_name\":\"Settings\"", unloads.Single());
            StringAssert.Contains("\"load_mode\":\"additive\"", unloads.Single());
            ImmutableAudience.OnSceneUnloaded(handle: 2);
            Assert.AreEqual(1, Blobs("scene_unloaded").Count, "an unload is reported once");
        }

        [Test]
        public void OnSceneUnloaded_NeedsAReportedLoad()
        {
            var config = MakeConfig(ConsentLevel.None);
            ImmutableAudience.Init(config);
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneUnloaded(handle: 2);

            Assert.IsEmpty(Blobs("scene_unloaded"), "the load was refused for consent, so there is nothing to close");
        }

        [Test]
        public void OnSceneUnloaded_NeedsAReportedLoad_WhenTheCapDroppedIt()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.MaxEventsPerSession = 1;
            ImmutableAudience.Init(config);
            ImmutableAudience.OnSceneLoaded("Menu", additive: false, handle: 1);
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);

            // A new session has a fresh cap, so only the missing load can explain no event.
            ImmutableAudience.SetConsent(ConsentLevel.None);
            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneUnloaded(handle: 2);

            Assert.IsEmpty(Blobs("scene_unloaded"));
        }

        [Test]
        public void OnSceneUnloaded_SwitchedOff_CapturesNothing()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.Enabled = false;
            ImmutableAudience.Init(config);
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);

            ImmutableAudience.OnSceneUnloaded(handle: 2);

            Assert.IsEmpty(Blobs("scene_unloaded"));
        }

        [Test]
        public void OnSceneLoaded_ASceneSeenWithoutConsent_NeverBecomesAPreviousScene()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            ImmutableAudience.OnSceneLoaded("Secret", additive: false);

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneLoaded("Level", additive: false);

            var blob = SceneLoadedBlobs().Single();
            StringAssert.DoesNotContain("previous_scene_name", blob);
            StringAssert.DoesNotContain("Secret", blob);
        }

        [Test]
        public void OnSceneLoaded_ASceneLoadedBeforeInit_IsForgottenWhenInitStartsWithoutConsent()
        {
            ImmutableAudience.OnSceneLoaded("Boot", additive: false);
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneLoaded("Menu", additive: false);

            StringAssert.DoesNotContain("previous_scene_name", SceneLoadedBlobs().Single());
        }

        [Test]
        public void OnSceneLoaded_DroppingToNone_ForgetsTheCurrentScreen()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.OnSceneLoaded("Menu", additive: false);

            ImmutableAudience.SetConsent(ConsentLevel.None);
            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneLoaded("Level", additive: false);

            var level = SceneLoadedBlobs().Single(b => b.Contains("\"scene_name\":\"Level\""));
            StringAssert.DoesNotContain("previous_scene_name", level);
        }

        [Test]
        public void OnSceneUnloaded_AfterAConsentCycle_DoesNotReportALoadFromTheEndedSession()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);

            ImmutableAudience.SetConsent(ConsentLevel.None);
            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnSceneUnloaded(handle: 2);

            Assert.IsEmpty(Blobs("scene_unloaded"));
        }

        [Test]
        public void OnSceneUnloaded_ForgetsScenesFromAnEarlierRun()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.OnSceneLoaded("Settings", additive: true, handle: 2);
            ImmutableAudience.Shutdown();
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnSceneUnloaded(handle: 2);

            Assert.IsEmpty(Blobs("scene_unloaded"), "its load belonged to a session that ended");
        }

        [Test]
        public void OnSceneUnloaded_BeforeInit_IsANoOp()
        {
            Assert.DoesNotThrow(() => ImmutableAudience.OnSceneUnloaded(handle: 2));
        }

        [Test]
        public void Init_NewInstall_SendsFirstLaunchOnce()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            Assert.AreEqual("1.0.0", SavedVersion());
            ImmutableAudience.Init(MakeConfig());

            Assert.AreEqual(1, Blobs("first_launch").Count);
            Assert.IsEmpty(Blobs("app_updated"));
        }

        [Test]
        public void Init_NewVersion_SendsAppUpdatedWithBothVersions()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            UseVersion("1.1.0");
            ImmutableAudience.Init(MakeConfig());

            var blob = Blobs("app_updated").Single();
            StringAssert.Contains("\"previous_version\":\"1.0.0\"", blob);
            StringAssert.Contains("\"version\":\"1.1.0\"", blob);
        }

        [Test]
        public void Init_ExistingPlayerFromAnOlderSdk_SendsNeitherEvent()
        {
            // Older SDK versions created the queue folder at Init, even at consent None.
            Directory.CreateDirectory(AudiencePaths.QueueDir(_testDir));
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());

            Assert.IsEmpty(Blobs("first_launch"));
            Assert.IsEmpty(Blobs("app_updated"));
            Assert.AreEqual("1.0.0", SavedVersion());
        }

        [Test]
        public void Init_BelowAnonymous_SendsNothingButStillRecordsTheVersion()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            ImmutableAudience.Shutdown();
            ImmutableAudience.Init(MakeConfig());

            Assert.IsEmpty(Blobs("first_launch"), "a later consent upgrade must not send a stale first_launch");
        }

        [Test]
        public void Init_FirstLaunchSwitchedOff_SendsNothingButStillRecordsTheVersion()
        {
            UseVersion("1.0.0");
            var off = MakeConfig();
            off.Autocapture.FirstLaunch.Enabled = false;
            ImmutableAudience.Init(off);
            ImmutableAudience.Shutdown();
            Assert.AreEqual("1.0.0", SavedVersion());
            ImmutableAudience.Init(MakeConfig());

            Assert.IsEmpty(Blobs("first_launch"));
        }

        [Test]
        public void Init_AppUpdatedSwitchedOff_SendsNothingButStillRecordsTheNewVersion()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            UseVersion("1.1.0");
            var off = MakeConfig();
            off.Autocapture.AppUpdated.Enabled = false;
            ImmutableAudience.Init(off);
            ImmutableAudience.Shutdown();

            Assert.IsEmpty(Blobs("app_updated"));
            Assert.AreEqual("1.1.0", SavedVersion());
        }

        [Test]
        public void Init_VersionChangeBelowAnonymous_SendsNothingButStillRecordsTheNewVersion()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            UseVersion("1.1.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            ImmutableAudience.Shutdown();
            Assert.AreEqual("1.1.0", SavedVersion());
            ImmutableAudience.Init(MakeConfig());

            Assert.IsEmpty(Blobs("app_updated"), "a later consent upgrade must not send a stale app_updated");
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.Full)]
        public void Init_ConsentGrantedLaterInTheSameRun_SendsFirstLaunchOnce(ConsentLevel granted)
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            Assert.IsEmpty(Blobs("first_launch"), "nothing is sent while consent is None");

            ImmutableAudience.SetConsent(granted);
            ImmutableAudience.SetConsent(ConsentLevel.None);
            ImmutableAudience.SetConsent(granted);

            Assert.AreEqual(1, Blobs("first_launch").Count, "held once, never replayed by a later consent change");
        }

        [Test]
        public void Init_VersionChangeThenConsentLaterInTheSameRun_SendsAppUpdatedWithBothVersions()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            UseVersion("1.1.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            Assert.IsEmpty(Blobs("app_updated"));

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            var blob = Blobs("app_updated").Single();
            StringAssert.Contains("\"previous_version\":\"1.0.0\"", blob);
            StringAssert.Contains("\"version\":\"1.1.0\"", blob);
        }

        [Test]
        public void Init_HeldFirstLaunch_IsDroppedIfTheGameQuitsBeforeConsent()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));
            ImmutableAudience.Shutdown();
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            Assert.IsEmpty(Blobs("first_launch"), "the launch was recorded, so a later run is not a first launch");
        }

        [Test]
        public void EraseAndStop_DropsAHeldFirstLaunch()
        {
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.EraseAndStop();
            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            Assert.IsEmpty(Blobs("first_launch"), "a launch held before the erase is an unsent event and must go with it");
        }

        [Test]
        public void Init_HeldFirstLaunch_RespectsTheGroupSwitchWhenConsentArrives()
        {
            UseVersion("1.0.0");
            var off = MakeConfig(ConsentLevel.None);
            off.Autocapture.FirstLaunch.Enabled = false;
            ImmutableAudience.Init(off);

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            Assert.IsEmpty(Blobs("first_launch"));
        }

        [Test]
        public void Init_ExistingPlayer_ConsentingLater_SendsNothing()
        {
            Directory.CreateDirectory(AudiencePaths.QueueDir(_testDir));
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            Assert.IsEmpty(Blobs("first_launch"));
        }

        [Test]
        public void Init_ADowngrade_AlsoSendsAppUpdated()
        {
            UseVersion("2.0.0");
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();
            UseVersion("1.0.0");
            ImmutableAudience.Init(MakeConfig());

            var blob = Blobs("app_updated").Single();
            StringAssert.Contains("\"previous_version\":\"2.0.0\"", blob);
            StringAssert.Contains("\"version\":\"1.0.0\"", blob);
        }

        [Test]
        public void Init_WithoutAGameVersion_SendsNeitherEvent()
        {
            ImmutableAudience.Init(MakeConfig());

            Assert.IsEmpty(Blobs("first_launch"));
            Assert.IsEmpty(Blobs("app_updated"));
        }

        [Test]
        public void OnSceneLoaded_BeforeInitAndAfterShutdown_IsANoOp()
        {
            Assert.DoesNotThrow(() => ImmutableAudience.OnSceneLoaded("Level1", additive: false));

            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Shutdown();

            Assert.DoesNotThrow(() => ImmutableAudience.OnSceneLoaded("Level1", additive: false));
        }
    }
}
