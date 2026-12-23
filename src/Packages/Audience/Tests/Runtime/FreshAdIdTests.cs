#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    // The Android advertising id is read fresh at every launch, game_launch waits for the
    // read, and nothing older ever stands in for it.
    [TestFixture]
    internal class FreshAdIdTests
    {
        private const string Gaid = "abcdef01-2345-6789-abcd-ef0123456789";
        private const string OldGaid = "00old000-0000-0000-0000-00000000cafe";

        private string _testDir = null!;
        private int _reads;
        private Action<AdIdReading?>? _complete;
        private int _originalWaitMs;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _reads = 0;
            _complete = null;
            _originalWaitMs = ImmutableAudience.GameLaunchAdIdWaitMs;
            ImmutableAudience.MobileAdIdReadProvider = done =>
            {
                _reads++;
                _complete = done;
            };
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            ImmutableAudience.MobileAdIdReadProvider = null;
            ImmutableAudience.GameLaunchAdIdWaitMs = _originalWaitMs;
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private class KeepOnDiskHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        private AudienceConfig MakeConfig(ConsentLevel consent = ConsentLevel.Full) =>
            new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = consent,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
                FlushSize = TestDefaults.FlushSize,
                HttpHandler = new KeepOnDiskHandler(),
                EnableMobileAttribution = true,
            };

        private List<Dictionary<string, object>> QueuedEvents()
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var dir = AudiencePaths.QueueDir(_testDir);
            if (!Directory.Exists(dir)) return new List<Dictionary<string, object>>();
            return Directory.GetFiles(dir, "*.json").Select(f => JsonReader.DeserializeObject(File.ReadAllText(f))).ToList();
        }

        private string RawQueue()
        {
            ImmutableAudience.FlushQueueToDiskForTesting();
            var dir = AudiencePaths.QueueDir(_testDir);
            return Directory.Exists(dir)
                ? string.Join("\n", Directory.GetFiles(dir, "*.json").Select(File.ReadAllText))
                : string.Empty;
        }

        private List<Dictionary<string, object>> Launches() =>
            QueuedEvents().Where(e => (string)e["eventName"] == "game_launch").ToList();

        private Dictionary<string, object> OnlyLaunch() => Launches().Single();

        private static Dictionary<string, object> Props(Dictionary<string, object> message) =>
            message.TryGetValue("properties", out var p) ? (Dictionary<string, object>)p : new Dictionary<string, object>();

        private static DateTime Stamp(Dictionary<string, object> message) =>
            DateTime.Parse((string)message["eventTimestamp"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        private static void WaitUntil(Func<bool> condition, string what, int timeoutMs = 5000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > until) Assert.Fail("Timed out waiting for " + what);
                Thread.Sleep(20);
            }
        }

        private void SeedOldCache()
        {
            var dir = AudiencePaths.AudienceDir(_testDir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(AudiencePaths.GAIDFile(_testDir), OldGaid + "\n0");
        }

        private static void AssertNoAdIdKeys(Dictionary<string, object> launch)
        {
            var props = Props(launch);
            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.IsFalse(props.ContainsKey("gaid_limit_ad_tracking"));
        }

        [Test]
        public void Init_AtFull_StartsTheReadOnce_AndHoldsGameLaunchUntilItFinishes()
        {
            ImmutableAudience.Init(MakeConfig());

            Assert.AreEqual(1, _reads);
            Assert.IsEmpty(Launches(), "game_launch waits for the read");
            Assert.IsNotEmpty(QueuedEvents().Where(e => (string)e["eventName"] == "session_start"),
                "only game_launch is held");

            _complete!(new AdIdReading(Gaid, false));

            var props = Props(OnlyLaunch());
            Assert.AreEqual(Gaid, props["gaid"]);
            Assert.AreEqual(false, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void HeldGameLaunch_KeepsItsLaunchTimeAndSession_WhenTheReadFinishesLater()
        {
            var before = DateTime.UtcNow;
            ImmutableAudience.Init(MakeConfig());
            var sessionId = ImmutableAudience.SessionId;
            Thread.Sleep(400);
            var readFinished = DateTime.UtcNow;

            _complete!(new AdIdReading(Gaid, false));

            var launch = OnlyLaunch();
            Assert.GreaterOrEqual(Stamp(launch), before.AddSeconds(-1));
            Assert.Less(Stamp(launch), readFinished.AddMilliseconds(-300), "the time Init ran, not the time it was sent");
            Assert.AreEqual(sessionId, launch["sessionId"]);
        }

        [Test]
        public void ARead_StillPendingAtTheDeadline_SendsNeitherKey_AndNeverFallsBackToTheOldCache()
        {
            SeedOldCache();
            ImmutableAudience.GameLaunchAdIdWaitMs = 200;
            ImmutableAudience.Init(MakeConfig());

            WaitUntil(() => Launches().Count == 1, "game_launch to leave at the deadline");

            AssertNoAdIdKeys(OnlyLaunch());
            Assert.IsFalse(RawQueue().Contains(OldGaid));

            _complete!(new AdIdReading(Gaid, false));
            Assert.AreEqual(1, Launches().Count, "a read that lands after the deadline sends nothing more");
            AssertNoAdIdKeys(OnlyLaunch());
        }

        [Test]
        public void TheOldCacheFile_IsNeverReadOrSent_EvenWhenTheFreshReadWorks()
        {
            SeedOldCache();
            ImmutableAudience.Init(MakeConfig());

            _complete!(new AdIdReading(Gaid, false));

            Assert.IsFalse(RawQueue().Contains(OldGaid));
            Assert.AreEqual(Gaid, Props(OnlyLaunch())["gaid"]);
        }

        [Test]
        public void AFailedRead_ReleasesAtOnce_WithNeitherKey()
        {
            SeedOldCache();
            ImmutableAudience.Init(MakeConfig());

            _complete!(null);

            AssertNoAdIdKeys(OnlyLaunch());
        }

        [Test]
        public void AReadThatThrowsWhenStarted_StillSendsGameLaunch_WithNeitherKey()
        {
            ImmutableAudience.MobileAdIdReadProvider = _ => throw new InvalidOperationException("no play services");

            ImmutableAudience.Init(MakeConfig());

            AssertNoAdIdKeys(OnlyLaunch());
        }

        [Test]
        public void TheDeletedId_IsSentAsLimitAdTracking_WithNoGaid()
        {
            ImmutableAudience.Init(MakeConfig());

            _complete!(new AdIdReading(AdIdReading.DeletedId, false));

            var props = Props(OnlyLaunch());
            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.AreEqual(true, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void LimitAdTracking_SendsTheFlagWithNoGaid()
        {
            ImmutableAudience.Init(MakeConfig());

            _complete!(new AdIdReading(Gaid, true));

            var props = Props(OnlyLaunch());
            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.AreEqual(true, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void TheFreshId_IsNeverWrittenToDisk()
        {
            ImmutableAudience.Init(MakeConfig());
            _complete!(new AdIdReading(Gaid, false));
            ImmutableAudience.Shutdown();

            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir)));
            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir) + ".tmp"));
            var files = Directory.GetFiles(_testDir, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "queue" + Path.DirectorySeparatorChar));
            foreach (var file in files)
                Assert.IsFalse(File.ReadAllText(file).Contains(Gaid), file);
        }

        [Test]
        public void Init_DoesNotWaitForTheRead()
        {
            var started = DateTime.UtcNow;
            ImmutableAudience.Init(MakeConfig());

            Assert.Less((DateTime.UtcNow - started).TotalSeconds, 3, "Init returns while the read is pending");
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.None)]
        public void BelowFull_StartsNoRead(ConsentLevel level)
        {
            ImmutableAudience.Init(MakeConfig(level));

            Assert.AreEqual(0, _reads);
        }

        [Test]
        public void WithAttributionOff_StartsNoRead()
        {
            var config = MakeConfig();
            config.EnableMobileAttribution = false;
            ImmutableAudience.Init(config);

            Assert.AreEqual(0, _reads);
            AssertNoAdIdKeys(OnlyLaunch());
        }

        // Pause covers going to the background on a phone.
        public enum Release
        {
            Pause,
            Flush,
            Shutdown,
        }

        [TestCase(Release.Pause)]
        [TestCase(Release.Flush)]
        [TestCase(Release.Shutdown)]
        public void HeldGameLaunch_IsReleasedAtOnce_WithItsOriginalTimestamp_AndNoAdId(Release release)
        {
            ImmutableAudience.Init(MakeConfig());
            var sessionId = ImmutableAudience.SessionId;
            Thread.Sleep(400);
            var releasedAt = DateTime.UtcNow;

            switch (release)
            {
                case Release.Pause: ImmutableAudience.OnPause(); break;
                case Release.Flush: ImmutableAudience.FlushAsync().GetAwaiter().GetResult(); break;
                case Release.Shutdown: ImmutableAudience.Shutdown(); break;
            }

            var launches = release == Release.Shutdown ? LaunchesOnDisk() : Launches();
            var launch = launches.Single();
            AssertNoAdIdKeys(launch);
            Assert.Less(Stamp(launch), releasedAt.AddMilliseconds(-300));
            Assert.AreEqual(sessionId, launch["sessionId"]);

            if (release == Release.Shutdown) return;
            _complete!(new AdIdReading(Gaid, false));
            Assert.AreEqual(1, Launches().Count, "a read that lands after the release sends nothing more");
            AssertNoAdIdKeys(OnlyLaunch());
        }

        [Test]
        public void Resume_DoesNotReleaseTheHeldGameLaunch()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.OnResume();

            Assert.IsEmpty(Launches());
        }

        private List<Dictionary<string, object>> LaunchesOnDisk()
        {
            var dir = AudiencePaths.QueueDir(_testDir);
            return Directory.GetFiles(dir, "*.json")
                .Select(f => JsonReader.DeserializeObject(File.ReadAllText(f)))
                .Where(e => (string)e["eventName"] == "game_launch")
                .ToList();
        }

        [Test]
        public void EraseAndStop_DropsTheHeldGameLaunch()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.EraseAndStop();
            _complete!(new AdIdReading(Gaid, false));

            Assert.IsEmpty(Launches());
            ImmutableAudience.Shutdown();
            var dir = AudiencePaths.QueueDir(_testDir);
            var raw = Directory.Exists(dir)
                ? string.Join("\n", Directory.GetFiles(dir, "*.json").Select(File.ReadAllText))
                : string.Empty;
            Assert.IsFalse(raw.Contains("game_launch"));
            Assert.IsFalse(raw.Contains(Gaid));
        }

        [Test]
        public void SetConsentNone_DropsTheHeldGameLaunch()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.SetConsent(ConsentLevel.None);
            _complete!(new AdIdReading(Gaid, false));

            Assert.IsEmpty(Launches());
            ImmutableAudience.Shutdown();
            var dir = AudiencePaths.QueueDir(_testDir);
            var raw = Directory.Exists(dir)
                ? string.Join("\n", Directory.GetFiles(dir, "*.json").Select(File.ReadAllText))
                : string.Empty;
            Assert.IsFalse(raw.Contains("game_launch"));
        }

        [Test]
        public void Reset_DropsTheHeldGameLaunch()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.Reset();
            _complete!(new AdIdReading(Gaid, false));

            Assert.IsEmpty(Launches());
            ImmutableAudience.Shutdown();
            var dir = AudiencePaths.QueueDir(_testDir);
            var raw = Directory.Exists(dir)
                ? string.Join("\n", Directory.GetFiles(dir, "*.json").Select(File.ReadAllText))
                : string.Empty;
            Assert.IsFalse(raw.Contains("game_launch"));
        }

        [Test]
        public void ConsentFallingToAnonymous_SendsTheHeldGameLaunch_WithoutTheAdIdKeys()
        {
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);

            var launch = OnlyLaunch();
            AssertNoAdIdKeys(launch);
            Assert.AreEqual("anonymous", launch["consentLevel"]);

            _complete!(new AdIdReading(Gaid, false));
            Assert.AreEqual(1, Launches().Count);
            AssertNoAdIdKeys(OnlyLaunch());
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.None)]
        public void ADroppingConsent_DeletesTheOldCacheFileAndItsTmp(ConsentLevel level)
        {
            SeedOldCache();
            File.WriteAllText(AudiencePaths.GAIDFile(_testDir) + ".tmp", OldGaid);
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.SetConsent(level);

            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir)));
            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir) + ".tmp"));
        }

        [Test]
        public void EraseAndStop_DeletesTheOldCacheFileAndItsTmp()
        {
            SeedOldCache();
            File.WriteAllText(AudiencePaths.GAIDFile(_testDir) + ".tmp", OldGaid);
            ImmutableAudience.Init(MakeConfig());

            ImmutableAudience.EraseAndStop();

            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir)));
            Assert.IsFalse(File.Exists(AudiencePaths.GAIDFile(_testDir) + ".tmp"));
        }

        [Test]
        public void AnOldCacheFileAnEraseCouldNotDelete_IsStillRememberedByTheEraseMarker()
        {
            var marker = new EraseMarker();
            marker.AdIdFiles.Add("gaid");
            EraseMarker.Save(_testDir, marker);

            Assert.IsTrue(CachedAdIds.IsHiddenByErase(_testDir, "gaid"));
            Assert.IsTrue(CachedAdIds.IsCachedFileName("gaid"));
            Assert.IsTrue(CachedAdIds.IsCachedFileName("gaid.tmp"));
        }
    }

    [TestFixture]
    internal class AdIdReadingTests
    {
        [Test]
        public void LimitAdTrackingTrue_OmitsRawGaid()
        {
            var props = new Dictionary<string, object>();
            new AdIdReading("aaaa-bbbb", limitAdTracking: true).AddTo(props);

            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.AreEqual(true, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void LimitAdTrackingFalse_ShipsGaid()
        {
            var props = new Dictionary<string, object>();
            new AdIdReading("aaaa-bbbb", limitAdTracking: false).AddTo(props);

            Assert.AreEqual("aaaa-bbbb", props["gaid"]);
            Assert.AreEqual(false, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void EmptyGaidLimitFalse_OmitsGaidKeepsFlag()
        {
            var props = new Dictionary<string, object>();
            new AdIdReading(string.Empty, limitAdTracking: false).AddTo(props);

            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.AreEqual(false, props["gaid_limit_ad_tracking"]);
        }

        [Test]
        public void TheAllZerosId_CountsAsLimitAdTracking_EvenWhenTheFlagIsOff()
        {
            var props = new Dictionary<string, object>();
            new AdIdReading("00000000-0000-0000-0000-000000000000", limitAdTracking: false).AddTo(props);

            Assert.IsFalse(props.ContainsKey("gaid"));
            Assert.AreEqual(true, props["gaid_limit_ad_tracking"]);
        }
    }

    [TestFixture]
    internal class HeldGameLaunchTests
    {
        private static Dictionary<string, object> Base() => new Dictionary<string, object> { ["version"] = "1.0" };

        [Test]
        public void ARead_BeforeTheDeadline_SendsOnceWithTheId()
        {
            var sent = new List<Dictionary<string, object>>();
            var held = new HeldGameLaunch(Base(), sent.Add, waitMs: 60_000);
            Action<AdIdReading?>? complete = null;
            held.Start(done => complete = done);

            complete!(new AdIdReading("aaaa", false));
            complete(new AdIdReading("bbbb", false));
            held.ReleaseWithoutAdId();

            Assert.AreEqual(1, sent.Count);
            Assert.AreEqual("aaaa", sent[0]["gaid"]);
            Assert.AreEqual("1.0", sent[0]["version"]);
        }

        [Test]
        public void TheDeadline_SendsOnceWithoutTheId_AndALateReadIsIgnored()
        {
            var sent = new List<Dictionary<string, object>>();
            var held = new HeldGameLaunch(Base(), d => { lock (sent) sent.Add(d); }, waitMs: 50);
            Action<AdIdReading?>? complete = null;
            held.Start(done => complete = done);

            var until = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (sent) if (sent.Count == 1) break;
                if (DateTime.UtcNow > until) Assert.Fail("deadline never fired");
                Thread.Sleep(10);
            }
            complete!(new AdIdReading("late", false));

            lock (sent)
            {
                Assert.AreEqual(1, sent.Count);
                Assert.IsFalse(sent[0].ContainsKey("gaid"));
                Assert.IsFalse(sent[0].ContainsKey("gaid_limit_ad_tracking"));
            }
        }

        [Test]
        public void Drop_SendsNothing_EvenIfTheReadFinishesOrTheDeadlinePasses()
        {
            var sent = new List<Dictionary<string, object>>();
            var held = new HeldGameLaunch(Base(), d => { lock (sent) sent.Add(d); }, waitMs: 50);
            Action<AdIdReading?>? complete = null;
            held.Start(done => complete = done);

            held.Drop();
            complete!(new AdIdReading("aaaa", false));
            Thread.Sleep(200);

            lock (sent) Assert.IsEmpty(sent);
        }

        [Test]
        public void DropAndRelease_WaitForASendAlreadyUnderWay()
        {
            using var sending = new ManualResetEventSlim(false);
            using var finishSend = new ManualResetEventSlim(false);
            var held = new HeldGameLaunch(Base(), _ => { sending.Set(); finishSend.Wait(5_000); }, waitMs: 60_000);
            Action<AdIdReading?>? complete = null;
            held.Start(done => complete = done);

            var reader = Task.Run(() => complete!(new AdIdReading("aaaa", false)));
            Assert.IsTrue(sending.Wait(5_000), "send never started");

            var drop = Task.Run(() => held.Drop());
            var release = Task.Run(() => held.ReleaseWithoutAdId());
            Assert.IsFalse(drop.Wait(200), "Drop returned while the send was still running");
            Assert.IsFalse(release.IsCompleted, "a release returned while the send was still running");

            finishSend.Set();
            Assert.IsTrue(Task.WaitAll(new[] { reader, drop, release }, 5_000));
        }

        [Test]
        public void AReaderThatThrows_ReleasesWithoutTheId()
        {
            var sent = new List<Dictionary<string, object>>();
            var held = new HeldGameLaunch(Base(), sent.Add, waitMs: 60_000);

            held.Start(_ => throw new InvalidOperationException("boom"));

            Assert.AreEqual(1, sent.Count);
            Assert.IsFalse(sent[0].ContainsKey("gaid"));
        }

        [Test]
        public void ASendThatThrows_DoesNotEscape()
        {
            var held = new HeldGameLaunch(Base(), _ => throw new InvalidOperationException("boom"), waitMs: 60_000);

            Assert.DoesNotThrow(() => held.Start(done => done(null)));
        }
    }
}
