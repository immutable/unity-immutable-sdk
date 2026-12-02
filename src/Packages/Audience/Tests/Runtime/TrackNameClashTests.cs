using System.Collections.Concurrent;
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
    internal class TrackNameClashTests
    {
        private string _testDir;
        private ConcurrentQueue<string> _lines;
        private System.Action<string> _priorWriter;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _lines = new ConcurrentQueue<string>();
            _priorWriter = Log.Writer;
            Log.Writer = _lines.Enqueue;
        }

        [TearDown]
        public void TearDown()
        {
            Log.Writer = _priorWriter;
            ImmutableAudience.ResetState();
            ImmutableAudience.LaunchContextProvider = null;
            ImmutableAudience.MobileInstallReferrerProvider = null;
            ImmutableAudience.MobileATTStatusProvider = null;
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

        private class NamedEvent : IEvent
        {
            public NamedEvent(string name) { EventName = name; }
            public string EventName { get; }
            public Dictionary<string, object> ToProperties() => new Dictionary<string, object>();
        }

        private List<string> ClashWarnings() =>
            _lines.Where(l => l.Contains("WARN") && l.Contains("already captures automatically")).ToList();

        private List<string> BuiltInWarnings() =>
            _lines.Where(l => l.Contains("WARN") && l.Contains("always sends itself")).ToList();

        private int Sent(string eventName)
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var queueDir = AudiencePaths.QueueDir(_testDir);
            if (!Directory.Exists(queueDir)) return 0;
            return Directory.GetFiles(queueDir, "*.json")
                .Select(File.ReadAllText)
                .Count(b => b.Contains($"\"{eventName}\""));
        }

        [TestCase("scene_loaded", "Scenes")]
        [TestCase("scene_unloaded", "Scenes")]
        [TestCase("first_launch", "FirstLaunch")]
        [TestCase("app_updated", "AppUpdated")]
        public void Track_NameOfAnEnabledGroup_WarnsOnceNamingTheSettingAndStillSends(string eventName, string group)
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track(eventName);
            ImmutableAudience.Track(eventName);
            ImmutableAudience.Track(eventName, new Dictionary<string, object> { ["level"] = 2 });

            var warning = ClashWarnings().Single();
            StringAssert.Contains($"Track(\"{eventName}\")", warning);
            StringAssert.Contains($"AudienceConfig.Autocapture.{group}.Enabled = false", warning);
            Assert.AreEqual(3, Sent(eventName));
        }

        [Test]
        public void Track_TypedEventWithAnEnabledGroupName_Warns()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track(new NamedEvent("first_launch"));
            ImmutableAudience.Track(new NamedEvent("first_launch"));

            StringAssert.Contains("first_launch", ClashWarnings().Single());
            Assert.AreEqual(2, Sent("first_launch"));
        }

        [Test]
        public void Track_EachNameWarnsSeparately()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track("scene_loaded");
            ImmutableAudience.Track("scene_unloaded");
            ImmutableAudience.Track("scene_loaded");

            Assert.AreEqual(2, ClashWarnings().Count);
        }

        [Test]
        public void Track_ButtonClicked_WarnsOnlyOnceTheGroupIsSwitchedOn()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Track("button_clicked");
            Assert.IsEmpty(ClashWarnings(), "group is off by default");
            ImmutableAudience.Shutdown();

            var config = MakeConfig();
            config.Autocapture.ButtonClicks.Enabled = true;
            ImmutableAudience.Init(config);
            ImmutableAudience.Track("button_clicked");
            ImmutableAudience.Track("button_clicked");

            StringAssert.Contains("AudienceConfig.Autocapture.ButtonClicks.Enabled = false", ClashWarnings().Single());
        }

        [Test]
        public void Track_GroupSwitchedOff_SendsWithoutWarning()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.Enabled = false;
            ImmutableAudience.Init(config);

            ImmutableAudience.Track("scene_loaded");

            Assert.IsEmpty(ClashWarnings());
            Assert.AreEqual(1, Sent("scene_loaded"));
        }

        [Test]
        public void Track_AfterShutdownAndInit_WarnsAgain()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Track("scene_loaded");
            ImmutableAudience.Shutdown();
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track("scene_loaded");

            Assert.AreEqual(2, ClashWarnings().Count);
        }

        [Test]
        public void Track_ConsentNone_SendsNothingAndDoesNotWarn()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.Track("scene_loaded");

            Assert.IsEmpty(ClashWarnings());
            Assert.AreEqual(0, Sent("scene_loaded"));
        }

        [Test]
        public void Track_ANameNoGroupCaptures_NeverWarns()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track("level_complete");
            ImmutableAudience.Track("Game_Launch");

            Assert.IsEmpty(ClashWarnings());
            Assert.IsEmpty(BuiltInWarnings());
        }

        [TestCase("game_launch")]
        [TestCase("session_start")]
        [TestCase("session_end")]
        [TestCase("session_heartbeat")]
        [TestCase("tracking_authorization_changed")]
        [TestCase("install_referrer_received")]
        public void Track_BuiltInName_WarnsOnceSayingItCannotBeSwitchedOffAndStillSends(string eventName)
        {
            ImmutableAudience.Init(MakeConfig());
            var before = Sent(eventName);

            ImmutableAudience.Track(eventName);
            ImmutableAudience.Track(eventName);
            ImmutableAudience.Track(eventName, new Dictionary<string, object> { ["level"] = 2 });

            var warning = BuiltInWarnings().Single();
            StringAssert.Contains($"Track(\"{eventName}\")", warning);
            StringAssert.Contains("cannot be switched off", warning);
            StringAssert.DoesNotContain("Autocapture", warning);
            Assert.IsEmpty(ClashWarnings());
            Assert.AreEqual(before + 3, Sent(eventName));
        }

        [TestCase("game_launch")]
        [TestCase("session_start")]
        [TestCase("session_end")]
        [TestCase("session_heartbeat")]
        [TestCase("tracking_authorization_changed")]
        [TestCase("install_referrer_received")]
        public void Track_TypedEventWithABuiltInName_Warns(string eventName)
        {
            ImmutableAudience.Init(MakeConfig());
            var before = Sent(eventName);

            ImmutableAudience.Track(new NamedEvent(eventName));
            ImmutableAudience.Track(new NamedEvent(eventName));

            StringAssert.Contains(eventName, BuiltInWarnings().Single());
            Assert.AreEqual(before + 2, Sent(eventName));
        }

        [Test]
        public void Track_EachBuiltInNameWarnsSeparately()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track("game_launch");
            ImmutableAudience.Track("session_start");
            ImmutableAudience.Track("game_launch");

            Assert.AreEqual(2, BuiltInWarnings().Count);
        }

        [Test]
        public void Track_BuiltInNameWarnsEvenWithEveryAutocaptureGroupOff()
        {
            var config = MakeConfig();
            config.Autocapture.Scenes.Enabled = false;
            config.Autocapture.FirstLaunch.Enabled = false;
            config.Autocapture.AppUpdated.Enabled = false;
            ImmutableAudience.Init(config);

            ImmutableAudience.Track("session_start");

            Assert.AreEqual(1, BuiltInWarnings().Count);
        }

        [Test]
        public void Track_AfterShutdownAndInit_WarnsAgainForABuiltInName()
        {
            ImmutableAudience.Init(MakeConfig());
            ImmutableAudience.Track("game_launch");
            ImmutableAudience.Shutdown();
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Track("game_launch");

            Assert.AreEqual(2, BuiltInWarnings().Count);
        }

        [Test]
        public void Track_BuiltInNameAtConsentNone_SendsNothingAndDoesNotWarn()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.Track("game_launch");

            Assert.IsEmpty(BuiltInWarnings());
            Assert.AreEqual(0, Sent("game_launch"));
        }

        [Test]
        public void TheSdksOwnBuiltInEvents_NeverWarn()
        {
            AttStatusStore.Save(_testDir, 2);
            ImmutableAudience.LaunchContextProvider = () => new Dictionary<string, object> { ["version"] = "1.0" };
            ImmutableAudience.MobileInstallReferrerProvider = () => "utm_source=google-play";
            ImmutableAudience.MobileATTStatusProvider = () => 3;
            var config = MakeConfig(ConsentLevel.Full);
            config.EnableMobileAttribution = true;
            ImmutableAudience.Init(config);
            ImmutableAudience.Shutdown();

            var blobs = Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json")
                .Select(File.ReadAllText).ToList();
            foreach (var name in new[]
            {
                "game_launch", "session_start", "session_end",
                "install_referrer_received", "tracking_authorization_changed",
            })
            {
                Assert.IsTrue(blobs.Any(b => b.Contains($"\"{name}\"")), $"{name} was not sent");
            }
            Assert.IsEmpty(BuiltInWarnings());
            Assert.IsEmpty(ClashWarnings());
        }

        [Test]
        public void EveryBuiltInEventConstant_IsInTheList()
        {
            var declared = typeof(BuiltInEvents)
                .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue())
                .ToList();

            Assert.IsNotEmpty(declared);
            CollectionAssert.AreEquivalent(declared, BuiltInEvents.All);

            var groupNames = System.Enum.GetValues(typeof(AutocaptureGroup)).Cast<AutocaptureGroup>()
                .SelectMany(AutocaptureGroups.EventNames);
            CollectionAssert.IsEmpty(groupNames.Intersect(BuiltInEvents.All),
                "a name in both lists would share one once per name warning");
        }

        [Test]
        public void TheSdksOwnCapture_NeverWarns()
        {
            ImmutableAudience.LaunchContextProvider = () => new Dictionary<string, object> { ["version"] = "1.0" };
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnSceneLoaded("Level1", additive: true);
            ImmutableAudience.OnSceneUnloaded(handle: 0);

            // The automatic events all went out.
            Assert.AreEqual(1, Sent("first_launch"));
            Assert.AreEqual(1, Sent("scene_loaded"));
            Assert.AreEqual(1, Sent("scene_unloaded"));
            Assert.IsEmpty(ClashWarnings());
        }
    }
}
