using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    // Which advertising and attribution data Core lets through at each consent
    // level. Fake providers stand in for what the Unity layer supplies on a device
    // (iOS and Android values together), so one setup exercises every provider.
    // The README table is the plain-language version of these tests.
    [TestFixture]
    internal class MobileAttributionConsentTests
    {
        private const string Idfa = "11111111-2222-3333-4444-555555555555";
        private const string Gaid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        private const string Referrer = "utm_source=consent_matrix";

        private string _testDir;
        private int _contextCalls;
        private int _skanCalls;
        private int _referrerCalls;
        private int _attStatusCalls;
        private int _idfaCalls;
        private int _adIdReads;
        private readonly List<bool> _includeAdIdsArgs = new List<bool>();

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _contextCalls = _skanCalls = _referrerCalls = _attStatusCalls = _idfaCalls = _adIdReads = 0;
            _includeAdIdsArgs.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            ImmutableAudience.MobileAttributionProvider = null;
            ImmutableAudience.MobileAttributionContextProvider = null;
            ImmutableAudience.MobileInstallReferrerProvider = null;
            ImmutableAudience.MobileATTStatusProvider = null;
            ImmutableAudience.MobileIDFAProvider = null;
            ImmutableAudience.MobileAdIdReadProvider = null;
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private AudienceConfig MakeConfig(ConsentLevel consent, bool attribution, HttpMessageHandler handler = null) =>
            new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = consent,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
                FlushSize = TestDefaults.FlushSize,
                HttpHandler = handler ?? new KeepOnDiskHandler(),
                EnableMobileAttribution = attribution,
            };

        // Returns 503 so the transport keeps files on disk for inspection.
        private class KeepOnDiskHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        // Accepts every batch and keeps what was posted.
        private class RecordingHandler : HttpMessageHandler
        {
            private readonly List<string> _bodies = new List<string>();

            internal List<Dictionary<string, object>> PostedMessages()
            {
                lock (_bodies)
                {
                    return _bodies
                        .SelectMany(b => ((List<object>)JsonReader.DeserializeObject(b)["messages"]).Cast<Dictionary<string, object>>())
                        .ToList();
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.Method == HttpMethod.Post && request.Content != null)
                {
                    var bytes = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    lock (_bodies) _bodies.Add(Decode(request, bytes));
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
            }

            private static string Decode(HttpRequestMessage request, byte[] bytes)
            {
                if (!request.Content.Headers.ContentEncoding.Contains("gzip"))
                    return Encoding.UTF8.GetString(bytes);

                using (var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress))
                using (var reader = new StreamReader(gzip, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        // The last launch saw ATT "denied", so this launch also reports a status change.
        // honourFlag models the Unity layer: below Full the context provider returns the ATT
        // status only. With it off the provider returns every id whatever the flag says, to
        // show Core does not rely on that.
        private void WireProviders(bool honourFlag = true)
        {
            ImmutableAudience.MobileAttributionProvider = () => { _skanCalls++; return true; };
            ImmutableAudience.MobileAttributionContextProvider = includeAdIds =>
            {
                _contextCalls++;
                _includeAdIdsArgs.Add(includeAdIds);
                var context = new Dictionary<string, object> { ["att_status"] = "authorized" };
                if (includeAdIds || !honourFlag)
                    context["idfa"] = Idfa;
                if (!honourFlag)
                {
                    context["gaid"] = Gaid;
                    context["gaid_limit_ad_tracking"] = false;
                }
                return context;
            };
            // The Android advertising id comes from its own read, made only at Full.
            ImmutableAudience.MobileAdIdReadProvider = done =>
            {
                _adIdReads++;
                done(new AdIdReading(Gaid, false));
            };
            ImmutableAudience.MobileInstallReferrerProvider = () => { _referrerCalls++; return Referrer; };
            ImmutableAudience.MobileATTStatusProvider = () => { _attStatusCalls++; return 3; };
            ImmutableAudience.MobileIDFAProvider = () => { _idfaCalls++; return Idfa; };
            AttStatusStore.Save(_testDir, 2);
        }

        private int ProviderCalls => _contextCalls + _skanCalls + _referrerCalls + _attStatusCalls + _idfaCalls + _adIdReads;

        private string[] QueueFiles()
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var dir = AudiencePaths.QueueDir(_testDir);
            return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json") : new string[0];
        }

        private List<Dictionary<string, object>> QueuedEvents() =>
            QueueFiles().Select(f => JsonReader.DeserializeObject(File.ReadAllText(f))).ToList();

        private string QueuedText() => string.Join("\n", QueueFiles().Select(File.ReadAllText));

        private static List<Dictionary<string, object>> Named(IEnumerable<Dictionary<string, object>> events, string eventName) =>
            events.Where(e => e.TryGetValue("eventName", out var n) && (string)n == eventName).ToList();

        private static Dictionary<string, object> Props(Dictionary<string, object> message) =>
            (Dictionary<string, object>)message["properties"];

        [TestCase(ConsentLevel.None)]
        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.Full)]
        public void Init_SendsAdvertisingIdsOnlyAtFull(ConsentLevel level)
        {
            WireProviders();
            ImmutableAudience.Init(MakeConfig(level, attribution: true));

            var events = QueuedEvents();
            if (level == ConsentLevel.None)
            {
                Assert.IsEmpty(events, "nothing is captured at None");
                Assert.AreEqual(0, ProviderCalls, "no provider runs at None");
                return;
            }

            var canIdentify = level == ConsentLevel.Full;
            var launch = Named(events, "game_launch").Single();
            var statusChange = Named(events, "tracking_authorization_changed").Single();

            // The ATT status is state, not an identifier: sent at Anonymous and Full.
            Assert.AreEqual("authorized", Props(launch)["att_status"]);
            Assert.AreEqual("authorized", Props(statusChange)["new_status"]);

            // Ad ids: Full only. The limit flag comes from the same lookup as the
            // advertising id, so it is Full only too. Scanning the raw text catches a
            // value that leaks under a different key or event, not just the known keys.
            var raw = QueuedText();
            Assert.AreEqual(canIdentify, Props(launch).ContainsKey("gaid_limit_ad_tracking"));
            Assert.AreEqual(canIdentify, Props(launch).ContainsKey("idfa"));
            Assert.AreEqual(canIdentify, Props(launch).ContainsKey("gaid"));
            Assert.AreEqual(canIdentify, Props(statusChange).ContainsKey("idfa"));
            Assert.AreEqual(canIdentify, raw.Contains(Idfa), "idfa value anywhere in the queue");
            Assert.AreEqual(canIdentify, raw.Contains(Gaid), "gaid value anywhere in the queue");
            Assert.AreEqual(canIdentify, raw.Contains(Referrer), "install referrer value anywhere in the queue");
            Assert.AreEqual(canIdentify ? 1 : 0, Named(events, "install_referrer_received").Count);

            // The level an event was captured at is stamped on it.
            Assert.That(events, Has.All.Matches<Dictionary<string, object>>(
                e => (string)e["consentLevel"] == level.ToLowercaseString()));
        }

        // The README states this: below Full the SDK reads the ATT status and registers
        // SKAdNetwork, and nothing else. No ad id is read and no fetch is started.
        [Test]
        public void Init_AtAnonymous_ReadsOnlyTheAttStatus_AndStartsNoAdIdLookup()
        {
            WireProviders();
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous, attribution: true));

            CollectionAssert.AreEqual(new[] { false }, _includeAdIdsArgs, "the context provider is told to read no ad id");
            Assert.AreEqual(0, _adIdReads, "the Android advertising id read is not started");
            Assert.AreEqual(0, _referrerCalls, "install referrer fetch is not started");
            Assert.AreEqual(1, _skanCalls);
            Assert.AreEqual(1, _attStatusCalls);
            Assert.AreEqual(0, _idfaCalls, "the status change event does not ask for the IDFA below Full");

            var raw = QueuedText();
            Assert.IsFalse(raw.Contains(Idfa));
            Assert.IsFalse(raw.Contains(Gaid));
            Assert.IsFalse(raw.Contains(Referrer));
        }

        [Test]
        public void Init_AtFull_TellsTheContextProviderToReadAdIds_AndFetchesTheReferrer()
        {
            WireProviders();
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full, attribution: true));

            CollectionAssert.AreEqual(new[] { true }, _includeAdIdsArgs);
            Assert.AreEqual(1, _adIdReads);
            Assert.AreEqual(1, _referrerCalls);
            Assert.AreEqual(1, _idfaCalls, "the status change event reads the IDFA at Full");
        }

        // A provider that ignores the flag still cannot get an id past Core below Full.
        [Test]
        public void Init_AtAnonymous_StripsAdIds_EvenWhenTheProviderIgnoresTheFlag()
        {
            WireProviders(honourFlag: false);
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous, attribution: true));

            var launch = Named(QueuedEvents(), "game_launch").Single();
            Assert.AreEqual("authorized", Props(launch)["att_status"]);
            Assert.IsFalse(Props(launch).ContainsKey("idfa"));
            Assert.IsFalse(Props(launch).ContainsKey("gaid"));
            var raw = QueuedText();
            Assert.IsFalse(raw.Contains(Idfa));
            Assert.IsFalse(raw.Contains(Gaid));
        }

        // Consent can drop between Init reading the ids at Full and the launch event being
        // captured. The level stamped at capture decides, so the ids are stripped from
        // that event. Only the event being captured is touched, never one already queued.
        [Test]
        public void ALaunchCapturedAfterTheConsentDrops_CarriesNoAdIds()
        {
            var downgraded = false;
            WireProviders();
            ImmutableAudience.MobileAttributionContextProvider = includeAdIds =>
            {
                _includeAdIdsArgs.Add(includeAdIds);
                if (!downgraded)
                {
                    downgraded = true;
                    ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
                }
                return new Dictionary<string, object> { ["att_status"] = "authorized", ["idfa"] = Idfa, ["gaid"] = Gaid };
            };

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full, attribution: true));

            var launch = Named(QueuedEvents(), "game_launch").Single();
            Assert.AreEqual("anonymous", launch["consentLevel"]);
            Assert.IsFalse(Props(launch).ContainsKey("idfa"));
            Assert.IsFalse(Props(launch).ContainsKey("gaid"));
            Assert.AreEqual("authorized", Props(launch)["att_status"]);
        }

        // The launch is judged by the level Init read at: a launch read at Anonymous does not
        // gain ad ids because consent rose before the event was captured.
        [Test]
        public void ALaunchReadAtAnonymous_CarriesNoAdIds_EvenIfConsentRisesBeforeCapture()
        {
            var raised = false;
            WireProviders();
            ImmutableAudience.MobileAttributionContextProvider = includeAdIds =>
            {
                _includeAdIdsArgs.Add(includeAdIds);
                if (!raised)
                {
                    raised = true;
                    ImmutableAudience.SetConsent(ConsentLevel.Full);
                }
                return new Dictionary<string, object> { ["att_status"] = "authorized", ["idfa"] = Idfa, ["gaid"] = Gaid };
            };

            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous, attribution: true));

            var launch = Named(QueuedEvents(), "game_launch").Single();
            Assert.AreEqual("full", launch["consentLevel"]);
            Assert.IsFalse(Props(launch).ContainsKey("idfa"));
            Assert.IsFalse(Props(launch).ContainsKey("gaid"));
        }

        [TestCase(ConsentLevel.None)]
        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.Full)]
        public void Init_WithAttributionOff_RunsNoProviderAndSendsNoAttributionData(ConsentLevel level)
        {
            WireProviders();
            ImmutableAudience.Init(MakeConfig(level, attribution: false));

            Assert.AreEqual(0, ProviderCalls);
            var raw = QueuedText();
            foreach (var attributionData in new[]
            {
                Idfa, Gaid, Referrer, "att_status", "gaid_limit_ad_tracking", "skan_registered",
                "install_referrer_received", "tracking_authorization_changed",
            })
            {
                Assert.IsFalse(raw.Contains(attributionData), attributionData);
            }
        }

        // The README states this: events captured before a downgrade are not rewritten
        // or dropped, so they are still sent with the level and ids they were captured with.
        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.None)]
        public void SetConsent_Downgrade_StillSendsEventsQueuedBeforeWithTheirCaptureTimeLevel(ConsentLevel downgradeTo)
        {
            WireProviders();
            var handler = new RecordingHandler();
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Full, attribution: true, handler));
            ImmutableAudience.FlushQueueToDiskForTesting();

            ImmutableAudience.SetConsent(downgradeTo);
            ImmutableAudience.Track("after_downgrade");
            ImmutableAudience.FlushQueueToDiskForTesting();
            ImmutableAudience.SendBatchForTesting();

            var posted = handler.PostedMessages();
            var launch = Named(posted, "game_launch").Single();
            Assert.AreEqual("full", launch["consentLevel"]);
            Assert.AreEqual(Idfa, Props(launch)["idfa"]);
            Assert.AreEqual(Gaid, Props(launch)["gaid"]);

            var after = Named(posted, "after_downgrade");
            if (downgradeTo == ConsentLevel.None)
            {
                Assert.IsEmpty(after, "an event captured at None is dropped");
                return;
            }
            Assert.AreEqual("anonymous", after.Single()["consentLevel"]);
        }

        [Test]
        public void SetConsent_RaisedDuringRun_AddsAdIdsOnlyFromTheNextLaunch()
        {
            WireProviders();
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous, attribution: true));
            var callsAtInit = ProviderCalls;

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            Assert.AreEqual(callsAtInit, ProviderCalls, "no provider runs on the upgrade");
            var rawAfterUpgrade = QueuedText();
            Assert.IsFalse(rawAfterUpgrade.Contains(Idfa));
            Assert.IsFalse(rawAfterUpgrade.Contains(Gaid));
            ImmutableAudience.Shutdown();

            // The consent level that was persisted wins over the config at the next launch.
            ImmutableAudience.Init(MakeConfig(ConsentLevel.Anonymous, attribution: true));

            var launches = Named(QueuedEvents(), "game_launch");
            Assert.AreEqual(2, launches.Count);
            Assert.IsFalse(Props(launches.Single(l => (string)l["consentLevel"] == "anonymous")).ContainsKey("idfa"));
            Assert.AreEqual(Idfa, Props(launches.Single(l => (string)l["consentLevel"] == "full"))["idfa"]);
        }
    }
}
