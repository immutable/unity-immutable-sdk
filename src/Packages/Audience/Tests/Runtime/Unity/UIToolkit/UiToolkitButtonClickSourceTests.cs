using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Immutable.Audience.Tests
{
    // Real UI Toolkit panels and events. A ClickEvent sent to an element is
    // what a pointer press and release on it ends in.
    [TestFixture]
    internal class UiToolkitButtonClickSourceTests
    {
        private const string Label = "Buy the secret sword";

        private string _testDir;
        private PanelSettings _panel;
        private Scene _extraScene;
        private readonly List<GameObject> _objects = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            ImmutableAudience.ResetState();
            _panel = ScriptableObject.CreateInstance<PanelSettings>();
        }

        [TearDown]
        public void TearDown()
        {
            ImmutableAudience.ResetState();
            Identity.Reset(_testDir);
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            if (_panel != null) Object.DestroyImmediate(_panel);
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

        private VisualElement MakeDocument(System.Action<GameObject> place = null)
        {
            var go = new GameObject("Ui", typeof(UIDocument));
            _objects.Add(go);
            place?.Invoke(go);
            var document = go.GetComponent<UIDocument>();
            document.panelSettings = _panel;
            return document.rootVisualElement;
        }

        private static Button MakeButton(VisualElement root, string name)
        {
            var button = new Button { name = name, text = Label };
            root.Add(button);
            return button;
        }

        private static void Click(VisualElement target)
        {
            using (var evt = ClickEvent.GetPooled())
            {
                evt.target = target;
                target.SendEvent(evt);
            }
        }

        private static void Submit(VisualElement target)
        {
            using (var evt = NavigationSubmitEvent.GetPooled())
            {
                evt.target = target;
                target.SendEvent(evt);
            }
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

        [UnityTest]
        public IEnumerator Click_OnAButton_SendsItsNameAndNeverItsLabel()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init();

            Click(button);

            var blob = Clicks().Single();
            StringAssert.Contains("\"element_id\":\"PlayButton\"", blob);
            StringAssert.Contains("\"element_type\":\"button\"", blob);
            StringAssert.DoesNotContain(Label, blob);
            StringAssert.DoesNotContain("secret", blob);
            StringAssert.Contains($"\"scene_name\":\"{SceneManager.GetActiveScene().name}\"", blob);
        }

        // A screen loaded on top of another has its own name, which is not the active scene's.
        [UnityTest]
        public IEnumerator Click_OnAButtonInADocumentInAnAdditiveScene_SendsThatScenesName()
        {
            _extraScene = SceneManager.CreateScene("AdditiveUi");
            var root = MakeDocument(go => SceneManager.MoveGameObjectToScene(go, _extraScene));
            var button = MakeButton(root, "BackButton");
            yield return null;
            Init();

            Click(button);

            var blob = Clicks().Single();
            StringAssert.Contains("\"scene_name\":\"AdditiveUi\"", blob);
            StringAssert.DoesNotContain(SceneManager.GetActiveScene().name + "\"", blob);
        }

        // A document kept across scenes sits in a pseudo-scene named DontDestroyOnLoad, which says nothing.
        [UnityTest]
        public IEnumerator Click_OnAButtonInADocumentKeptWithDontDestroyOnLoad_SendsTheActiveScenesNameInstead()
        {
            var root = MakeDocument(go => Object.DontDestroyOnLoad(go));
            var button = MakeButton(root, "HudButton");
            Assert.AreEqual("DontDestroyOnLoad", _objects[0].scene.name, "precondition");
            yield return null;
            Init();

            Click(button);

            var blob = Clicks().Single();
            StringAssert.Contains($"\"scene_name\":\"{SceneManager.GetActiveScene().name}\"", blob);
            StringAssert.DoesNotContain("DontDestroyOnLoad", blob);
        }

        [UnityTest]
        public IEnumerator Click_OnSomethingInsideAButton_IsReportedAsTheButton()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            var icon = new VisualElement { name = "Icon" };
            button.Add(icon);
            yield return null;
            Init();

            Click(icon);

            var blob = Clicks().Single();
            StringAssert.Contains("PlayButton", blob);
            StringAssert.DoesNotContain("Icon", blob);
        }

        [UnityTest]
        public IEnumerator Click_OnSomethingThatIsNotAButton_SendsNothing()
        {
            var root = MakeDocument();
            var panel = new VisualElement { name = "ShopPanel" };
            root.Add(panel);
            yield return null;
            Init();

            Click(panel);

            Assert.IsEmpty(Clicks());
        }

        [UnityTest]
        public IEnumerator Click_OnAButtonWithNoName_IsSkippedAndDoesNotSpendTheCap()
        {
            var root = MakeDocument();
            var nameless = MakeButton(root, null);
            var named = MakeButton(root, "PlayButton");
            yield return null;
            Init(cap: 1);

            Click(nameless);
            Click(named);

            StringAssert.Contains("PlayButton", Clicks().Single());
        }

        [UnityTest]
        public IEnumerator Click_OnAButtonAddedAfterStart_IsCaptured()
        {
            var root = MakeDocument();
            yield return null;
            Init();

            var late = MakeButton(root, "LateButton");
            Click(late);

            StringAssert.Contains("LateButton", Clicks().Single());
        }

        [UnityTest]
        public IEnumerator Submit_OnAFocusedButton_IsCapturedLikeAClick()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init();

            // Keyboard and gamepad events go to the focused element, whatever
            // target an event is given.
            button.Focus();
            yield return null;
            Submit(button);

            StringAssert.Contains("PlayButton", Clicks().Single());
        }

        [UnityTest]
        public IEnumerator Click_TwoDocumentsOnOnePanel_SendsOneEvent()
        {
            var first = MakeDocument();
            var second = MakeDocument();
            var button = MakeButton(second, "PlayButton");
            MakeButton(first, "OtherButton");
            yield return null;
            Init();

            Click(button);

            Assert.AreEqual(1, Clicks().Count);
        }

        [UnityTest]
        public IEnumerator Click_GroupLeftAtItsDefault_SendsNothing()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init(buttons: false);

            Click(button);

            Assert.IsEmpty(Clicks());
        }

        [UnityTest]
        public IEnumerator Click_ConsentNone_SendsNothingUntilConsentIsGiven()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init(consent: ConsentLevel.None);

            Click(button);
            Assert.IsEmpty(Clicks());

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            Click(button);

            Assert.AreEqual(1, Clicks().Count);
        }

        [UnityTest]
        public IEnumerator Click_StopsAtTheSessionCap()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init(cap: 3);

            for (var i = 0; i < 10; i++) Click(button);

            Assert.AreEqual(3, Clicks().Count);
        }

        [UnityTest]
        public IEnumerator Shutdown_RemovesTheHooksAndAnotherInitHooksOnceAgain()
        {
            var root = MakeDocument();
            var button = MakeButton(root, "PlayButton");
            yield return null;
            Init();
            ImmutableAudience.Shutdown();

            Click(button);

            Init();
            Click(button);

            Assert.AreEqual(1, Clicks().Count);
        }
    }
}
