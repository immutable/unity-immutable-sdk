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
            ImmutableAudience.Track("game_launch");

            Assert.IsEmpty(ClashWarnings());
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
