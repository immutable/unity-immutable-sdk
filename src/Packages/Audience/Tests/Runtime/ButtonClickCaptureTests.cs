using System;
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
    // The core half of button click capture: the group's switch, consent, cap
    // and sampling, and the properties of the event. The Unity hooks that find
    // the buttons are tested in their own assemblies.
    [TestFixture]
    internal class ButtonClickCaptureTests
    {
        private string _testDir;
        private ConcurrentQueue<string> _lines;
        private Action<string> _priorWriter;
        private Action _priorStart;
        private Action _priorStop;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _lines = new ConcurrentQueue<string>();
            _priorWriter = Log.Writer;
            Log.Writer = _lines.Enqueue;
            _priorStart = ImmutableAudience.ButtonCaptureStart;
            _priorStop = ImmutableAudience.ButtonCaptureStop;
            ImmutableAudience.ButtonCaptureStart = null;
            ImmutableAudience.ButtonCaptureStop = null;
        }

        [TearDown]
        public void TearDown()
        {
            Log.Writer = _priorWriter;
            ImmutableAudience.ResetState();
            ImmutableAudience.ButtonCaptureStart = _priorStart;
            ImmutableAudience.ButtonCaptureStop = _priorStop;
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private AudienceConfig MakeConfig(ConsentLevel consent = ConsentLevel.Anonymous, bool buttons = true)
        {
            var config = new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = consent,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
                FlushSize = TestDefaults.FlushSize,
                HttpHandler = new KeepOnDiskHandler(),
            };
            config.Autocapture.ButtonClicks.Enabled = buttons;
            return config;
        }

        // Returns 503 so the transport keeps files on disk for inspection.
        private class KeepOnDiskHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        private List<string> Clicks()
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var queueDir = AudiencePaths.QueueDir(_testDir);
            if (!Directory.Exists(queueDir)) return new List<string>();
            return Directory.GetFiles(queueDir, "*.json")
                .Select(File.ReadAllText)
                .Where(b => b.Contains("\"button_clicked\""))
                .ToList();
        }

        [Test]
        public void GroupDefaults_ButtonClicksIsTheOnlyGroupThatIsOffAndSendsAtMost50()
        {
            var config = new AutocaptureConfig();

            Assert.IsFalse(config.ButtonClicks.Enabled);
            Assert.AreEqual(50, config.ButtonClicks.MaxEventsPerSession);
            Assert.AreEqual(1.0, config.ButtonClicks.SessionSampleRate);
            Assert.IsTrue(config.Scenes.Enabled);
            Assert.IsTrue(config.FirstLaunch.Enabled);
            Assert.IsTrue(config.AppUpdated.Enabled);
        }

        [Test]
        public void OnButtonClicked_GroupLeftAtItsDefault_CapturesNothing()
        {
            ImmutableAudience.Init(MakeConfig(buttons: false));

            ImmutableAudience.OnButtonClicked("PlayButton", "button");

            Assert.IsEmpty(Clicks());
        }

        [Test]
        public void OnButtonClicked_SwitchedOn_QueuesTheNameAndTypeOnly()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnButtonClicked("PlayButton", "button");

            var blob = Clicks().Single();
            StringAssert.Contains("\"element_id\":\"PlayButton\"", blob);
            StringAssert.Contains("\"element_type\":\"button\"", blob);
            StringAssert.DoesNotContain("button_text", blob);
            StringAssert.DoesNotContain("label", blob);
            StringAssert.DoesNotContain("scene_name", blob);
        }

        [Test]
        public void OnButtonClicked_WithAScene_SendsItsNameSoARepeatedButtonNameIsTold()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnButtonClicked("BackButton", "button", "Settings");
            ImmutableAudience.OnButtonClicked("BackButton", "button", "Shop");

            var blobs = Clicks();
            Assert.AreEqual(2, blobs.Count);
            Assert.AreEqual(1, blobs.Count(b => b.Contains("\"scene_name\":\"Settings\"")));
            Assert.AreEqual(1, blobs.Count(b => b.Contains("\"scene_name\":\"Shop\"")));
        }

        [TestCase(null)]
        [TestCase("")]
        public void OnButtonClicked_WithNoScene_LeavesThePropertyOutAndStillSends(string scene)
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnButtonClicked("PlayButton", "button", scene);

            var blob = Clicks().Single();
            StringAssert.Contains("PlayButton", blob);
            StringAssert.DoesNotContain("scene_name", blob);
        }

        [Test]
        public void OnButtonClicked_ConsentNone_CapturesNothingAndAnonymousOnwardDoes()
        {
            ImmutableAudience.Init(MakeConfig(ConsentLevel.None));

            ImmutableAudience.OnButtonClicked("PlayButton", "button");
            Assert.IsEmpty(Clicks());

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            ImmutableAudience.OnButtonClicked("QuitButton", "button");

            var blob = Clicks().Single();
            StringAssert.Contains("QuitButton", blob);
        }

        [TestCase(null)]
        [TestCase("")]
        public void OnButtonClicked_NoName_IsSkippedAndDoesNotSpendTheCap(string name)
        {
            var config = MakeConfig();
            config.Autocapture.ButtonClicks.MaxEventsPerSession = 1;
            ImmutableAudience.Init(config);

            ImmutableAudience.OnButtonClicked(name, "button");
            ImmutableAudience.OnButtonClicked("PlayButton", "button");

            StringAssert.Contains("PlayButton", Clicks().Single());
        }

        [Test]
        public void OnButtonClicked_VeryLongName_IsCutTo256CharactersLikeEveryStringProperty()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnButtonClicked(new string('b', 1000), "button");

            var blob = Clicks().Single();
            StringAssert.Contains(new string('b', 256), blob);
            StringAssert.DoesNotContain(new string('b', 257), blob);
        }

        [Test]
        public void OnButtonClicked_StopsAtTheSessionCap()
        {
            var config = MakeConfig();
            config.Autocapture.ButtonClicks.MaxEventsPerSession = 3;
            ImmutableAudience.Init(config);

            for (var i = 0; i < 10; i++) ImmutableAudience.OnButtonClicked("PlayButton", "button");

            Assert.AreEqual(3, Clicks().Count);
        }

        [Test]
        public void OnButtonClicked_SampledOutSession_CapturesNothing()
        {
            var config = MakeConfig();
            config.Autocapture.ButtonClicks.SessionSampleRate = 0;
            ImmutableAudience.Init(config);

            ImmutableAudience.OnButtonClicked("PlayButton", "button");

            Assert.IsEmpty(Clicks());
        }

        [Test]
        public void OnButtonClicked_BeforeInit_DoesNothing()
        {
            Assert.DoesNotThrow(() => ImmutableAudience.OnButtonClicked("PlayButton", "button"));
        }

        [Test]
        public void IsAutocaptureEnabled_FollowsTheSwitchAndTheLifecycle()
        {
            Assert.IsFalse(ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks));

            ImmutableAudience.Init(MakeConfig(buttons: false));
            Assert.IsFalse(ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks));
            Assert.IsTrue(ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.Scenes));
            ImmutableAudience.Shutdown();

            ImmutableAudience.Init(MakeConfig());
            Assert.IsTrue(ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks));
            ImmutableAudience.Shutdown();
            Assert.IsFalse(ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks));
        }

        [Test]
        public void Init_StartsTheButtonHooksOnlyWhenTheGroupIsOnAndShutdownStopsThem()
        {
            var starts = 0;
            var stops = 0;
            ImmutableAudience.ButtonCaptureStart = () => starts++;
            ImmutableAudience.ButtonCaptureStop = () => stops++;

            ImmutableAudience.Init(MakeConfig(buttons: false));
            Assert.AreEqual(0, starts, "group off");
            ImmutableAudience.Shutdown();

            ImmutableAudience.Init(MakeConfig());
            Assert.AreEqual(1, starts, "group on");
            Assert.AreEqual(1, stops, "stopped by the first Shutdown only, which had no start");
            ImmutableAudience.Shutdown();
            Assert.AreEqual(2, stops);
        }

        [Test]
        public void Init_AHookThatThrows_LogsAWarningAndInitStillWorks()
        {
            ImmutableAudience.ButtonCaptureStart = () => throw new InvalidOperationException("boom");

            Assert.DoesNotThrow(() => ImmutableAudience.Init(MakeConfig()));

            Assert.IsTrue(ImmutableAudience.Initialized);
            Assert.IsTrue(_lines.Any(l => l.Contains("WARN") && l.Contains("Button hook threw")));
        }
    }
}
