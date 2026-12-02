using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Immutable.Audience.Unity;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Immutable.Audience.Tests
{
    // Real uGUI buttons: onClick.Invoke() is what a pointer, key or gamepad
    // press ends in, so it stands in for the player.
    [TestFixture]
    internal class UGuiButtonClickSourceTests
    {
        private const string Label = "Buy the secret sword";

        private string _testDir;
        private GameObject _canvas;
        private Scene _extraScene;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            ImmutableAudience.ResetState();
            _canvas = new GameObject("Canvas", typeof(Canvas));
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            Identity.Reset(_testDir);
            if (_canvas != null) Object.DestroyImmediate(_canvas);
            if (Directory.Exists(_testDir)) Directory.Delete(_testDir, recursive: true);
        }

        [UnityTearDown]
        public IEnumerator UnloadTheExtraScene()
        {
            if (_extraScene.IsValid() && _extraScene.isLoaded) yield return SceneManager.UnloadSceneAsync(_extraScene);
            _extraScene = default;
        }

        private class KeepOnDisk : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }

        private void Init(bool buttons = true, ConsentLevel consent = ConsentLevel.Anonymous, int cap = 50)
        {
            var config = new AudienceConfig
            {
                PublishableKey = "pk_imapik-test-key1",
                Consent = consent,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = 600,
                FlushSize = 1000,
                HttpHandler = new KeepOnDisk(),
            };
            config.Autocapture.ButtonClicks.Enabled = buttons;
            config.Autocapture.ButtonClicks.MaxEventsPerSession = cap;
            ImmutableAudience.Init(config);
        }

        // A button with a visible label, as a game would build one.
        private Button MakeButton(string name, Transform parent = null)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent != null ? parent : _canvas.transform, false);
            var text = new GameObject("Text", typeof(RectTransform), typeof(Text));
            text.transform.SetParent(go.transform, false);
            text.GetComponent<Text>().text = Label;
            return go.GetComponent<Button>();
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

        private static void Rescan() => ButtonClickCapture.OnSceneLoaded(SceneManager.GetActiveScene());

        [Test]
        public void Click_OnAButtonThereAtStart_SendsItsNameAndNeverItsLabel()
        {
            var button = MakeButton("PlayButton");
            Init();

            button.onClick.Invoke();

            var blob = Clicks().Single();
            StringAssert.Contains("\"element_id\":\"PlayButton\"", blob);
            StringAssert.Contains("\"element_type\":\"button\"", blob);
            StringAssert.DoesNotContain(Label, blob);
            StringAssert.DoesNotContain("secret", blob);
            StringAssert.Contains($"\"scene_name\":\"{SceneManager.GetActiveScene().name}\"", blob);
        }

        // A screen loaded on top of another has its own name, which is not the active scene's.
        [Test]
        public void Click_OnAButtonInAnAdditiveScene_SendsThatScenesName()
        {
            _extraScene = SceneManager.CreateScene("AdditiveButtons");
            SceneManager.MoveGameObjectToScene(_canvas, _extraScene);
            var button = MakeButton("BackButton");
            Init();

            button.onClick.Invoke();

            var blob = Clicks().Single();
            StringAssert.Contains("\"scene_name\":\"AdditiveButtons\"", blob);
            StringAssert.DoesNotContain(SceneManager.GetActiveScene().name + "\"", blob);
        }

        // A canvas kept across scenes sits in a pseudo-scene named DontDestroyOnLoad, which says nothing.
        [Test]
        public void Click_OnAButtonKeptWithDontDestroyOnLoad_SendsTheActiveScenesNameInstead()
        {
            Object.DontDestroyOnLoad(_canvas);
            var button = MakeButton("HudButton");
            Assert.AreEqual("DontDestroyOnLoad", button.gameObject.scene.name, "precondition");
            Init();

            button.onClick.Invoke();

            var blob = Clicks().Single();
            StringAssert.Contains($"\"scene_name\":\"{SceneManager.GetActiveScene().name}\"", blob);
            StringAssert.DoesNotContain("DontDestroyOnLoad", blob);
        }

        [Test]
        public void Click_OnAButtonInAnInactivePanel_IsCapturedOnceThePanelOpens()
        {
            var panel = new GameObject("ShopPanel", typeof(RectTransform));
            panel.transform.SetParent(_canvas.transform, false);
            var button = MakeButton("BuyButton", panel.transform);
            panel.SetActive(false);
            Init();

            panel.SetActive(true);
            button.onClick.Invoke();

            StringAssert.Contains("BuyButton", Clicks().Single());
        }

        [Test]
        public void Click_OnAButtonMadeAfterStart_IsCapturedFromTheNextSceneLoad()
        {
            Init();
            var late = MakeButton("LateButton");

            late.onClick.Invoke();
            Assert.IsEmpty(Clicks(), "not seen yet");

            Rescan();
            late.onClick.Invoke();

            StringAssert.Contains("LateButton", Clicks().Single());
        }

        [Test]
        public void Rescanning_NeverHooksAButtonTwice()
        {
            var button = MakeButton("PlayButton");
            Init();

            Rescan();
            Rescan();
            button.onClick.Invoke();

            Assert.AreEqual(1, Clicks().Count);
        }

        [Test]
        public void Click_GroupLeftAtItsDefault_SendsNothing()
        {
            var button = MakeButton("PlayButton");
            Init(buttons: false);

            button.onClick.Invoke();

            Assert.IsEmpty(Clicks());
        }

        [Test]
        public void Click_ConsentNone_SendsNothingUntilConsentIsGiven()
        {
            var button = MakeButton("PlayButton");
            Init(consent: ConsentLevel.None);

            button.onClick.Invoke();
            Assert.IsEmpty(Clicks());

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            button.onClick.Invoke();

            Assert.AreEqual(1, Clicks().Count);
        }

        [Test]
        public void Click_StopsAtTheSessionCap()
        {
            var button = MakeButton("PlayButton");
            Init(cap: 3);

            for (var i = 0; i < 10; i++) button.onClick.Invoke();

            Assert.AreEqual(3, Clicks().Count);
        }

        [Test]
        public void Shutdown_RemovesTheHooksAndAnotherInitHooksOnceAgain()
        {
            var button = MakeButton("PlayButton");
            var gameClicks = 0;
            button.onClick.AddListener(() => gameClicks++);
            Init();
            ImmutableAudience.Shutdown();

            button.onClick.Invoke();
            Assert.AreEqual(1, gameClicks, "the game's own listener is untouched");

            Init();
            button.onClick.Invoke();

            Assert.AreEqual(2, gameClicks);
            Assert.AreEqual(1, Clicks().Count);
        }

        [Test]
        public void DestroyedButtons_AreForgottenWithoutAnError()
        {
            var button = MakeButton("GoneButton");
            Init();
            Object.DestroyImmediate(button.gameObject);

            Assert.DoesNotThrow(Rescan);
            Assert.IsEmpty(Clicks());
        }
    }
}
