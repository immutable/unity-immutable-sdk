using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.SceneManagement;

namespace Immutable.Audience.Tests
{
    // The Unity side of scene capture: Unity's load mode and scene handle
    // become the SDK calls. The hooks are private, so they are driven directly.
    [TestFixture]
    internal class SceneHooksTests
    {
        private string _testDir;
        private Action<Scene, LoadSceneMode> _loaded;
        private Action<Scene> _unloaded;

        // Returns 503 so the transport keeps files on disk for inspection.
        private class KeepOnDisk : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        [SetUp]
        public void SetUp()
        {
            var hooks = Type.GetType("Immutable.Audience.Unity.AudienceUnityHooks, Immutable.Audience.Unity");
            Assert.NotNull(hooks, "AudienceUnityHooks");
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            _loaded = (Action<Scene, LoadSceneMode>)Delegate.CreateDelegate(
                typeof(Action<Scene, LoadSceneMode>), hooks.GetMethod("OnSceneLoaded", flags));
            _unloaded = (Action<Scene>)Delegate.CreateDelegate(
                typeof(Action<Scene>), hooks.GetMethod("OnSceneUnloaded", flags));

            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            ImmutableAudience.ResetState();
            ImmutableAudience.Init(new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = ConsentLevel.Anonymous,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = TestDefaults.FlushIntervalSeconds,
                FlushSize = TestDefaults.FlushSize,
                HttpHandler = new KeepOnDisk(),
            });
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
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

        [Test]
        public void SceneLoaded_MapsUnitysLoadModeToSingleAndAdditive()
        {
            var scene = SceneManager.GetActiveScene();

            _loaded(scene, LoadSceneMode.Single);
            _loaded(scene, LoadSceneMode.Additive);

            var blobs = Blobs("scene_loaded");
            Assert.AreEqual(2, blobs.Count);
            Assert.IsTrue(blobs.Any(b => b.Contains("\"load_mode\":\"single\"")));
            Assert.IsTrue(blobs.Any(b => b.Contains("\"load_mode\":\"additive\"")));
        }

        [Test]
        public void SceneUnloaded_UsesTheSceneHandle_AndReportsAnAdditiveCloseOnce()
        {
            var scene = SceneManager.GetActiveScene();
            _loaded(scene, LoadSceneMode.Additive);

            _unloaded(scene);
            _unloaded(scene);

            Assert.AreEqual(1, Blobs("scene_unloaded").Count);
        }

        [Test]
        public void SceneUnloaded_ForASingleModeScene_SendsNothing()
        {
            var scene = SceneManager.GetActiveScene();
            _loaded(scene, LoadSceneMode.Single);

            _unloaded(scene);

            Assert.IsEmpty(Blobs("scene_unloaded"));
        }
    }
}
