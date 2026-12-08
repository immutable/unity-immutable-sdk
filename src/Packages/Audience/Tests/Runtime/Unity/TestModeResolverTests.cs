using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Immutable.Audience.Unity;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    // Editor runs are marked as test traffic by the Unity layer, whatever the
    // studio sets. In a build, TestMode alone decides. Application.isEditor is
    // always true in these tests, so each case passes the value in.
    [TestFixture]
    internal class TestModeResolverTests
    {
        private string _testDir;
        private System.Func<bool, bool> _installedResolver;

        // Returns 503 so the transport keeps files on disk for inspection.
        private class KeepOnDisk : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            ImmutableAudience.ResetState();
            _installedResolver = ImmutableAudience.TestModeResolver;
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            ImmutableAudience.TestModeResolver = _installedResolver;
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        private List<Dictionary<string, object>> SendEveryMessageType(bool testMode)
        {
            ImmutableAudience.Init(new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = ConsentLevel.Full,
                TestMode = testMode,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
                FlushSize = TestDefaults.FlushSize,
                HttpHandler = new KeepOnDisk(),
            });
            ImmutableAudience.Track("custom_event");
            ImmutableAudience.Identify("player_steam", IdentityType.Steam);
            ImmutableAudience.Alias("player_steam", IdentityType.Steam, "email|player_passport", IdentityType.Passport);
            ImmutableAudience.FlushQueueToDiskForTesting();

            var msgs = Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json")
                .Select(f => JsonReader.DeserializeObject(File.ReadAllText(f)))
                .ToList();

            foreach (var type in new[] { "track", "identify", "alias" })
                Assert.IsTrue(msgs.Any(m => (string)m["type"] == type), $"expected a queued {type}");
            Assert.IsTrue(msgs.Any(m => m.TryGetValue("eventName", out var n) && (string)n == "game_launch"));
            return msgs;
        }

        [TestCase(true, true, true)]
        [TestCase(true, false, true)]
        [TestCase(false, true, true)]
        [TestCase(false, false, false)]
        public void EveryMessage_IsMarkedTest_WhenTestModeOrEditor(bool isEditor, bool testMode, bool expectTest)
        {
            AudienceUnityHooks.InstallTestModeResolver(isEditor);

            foreach (var msg in SendEveryMessageType(testMode))
            {
                Assert.AreEqual(expectTest, msg.ContainsKey("test"), $"{msg["type"]} test flag");
                if (expectTest) Assert.AreEqual(true, msg["test"]);
            }
        }
    }
}
