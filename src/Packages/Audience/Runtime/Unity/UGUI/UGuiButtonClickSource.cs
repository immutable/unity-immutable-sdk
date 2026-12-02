#nullable enable

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;
using UnityEngine.UI;

[assembly: AlwaysLinkAssembly]

namespace Immutable.Audience.Unity.UGUI
{
    // uGUI has no global click event, so each button gets a listener on its
    // onClick. Buttons are found when the SDK starts and on each scene load.
    // That includes inactive ones, which a closed menu panel is full of. A
    // button created later, such as an instantiated prefab, waits for the next
    // scene load.
    [Preserve]
    internal sealed class UGuiButtonClickSource : IButtonClickSource
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() => ButtonClickCapture.Register(new UGuiButtonClickSource());

        private readonly Dictionary<Button, UnityAction> _hooked = new Dictionary<Button, UnityAction>();
        private readonly List<Button> _found = new List<Button>();

        public void AttachAll()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++) AttachScene(SceneManager.GetSceneAt(i));

            // Objects kept with DontDestroyOnLoad are in no listed scene. Enabled ones are in this list.
            foreach (var selectable in Selectable.allSelectablesArray)
                if (selectable is Button button) Hook(button);
        }

        public void AttachScene(Scene scene)
        {
            if (!scene.isLoaded) return;
            Prune();
            foreach (var root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(true, _found);
                foreach (var button in _found) Hook(button);
            }
            _found.Clear();
        }

        public void DetachAll()
        {
            foreach (var pair in _hooked)
                if (pair.Key != null) pair.Key.onClick.RemoveListener(pair.Value);
            _hooked.Clear();
        }

        private void Hook(Button button)
        {
            if (button == null || _hooked.ContainsKey(button)) return;
            UnityAction listener = () =>
            {
                if (button != null) ButtonClickCapture.Report(button.gameObject.name, button.gameObject);
            };
            button.onClick.AddListener(listener);
            _hooked.Add(button, listener);
        }

        // Forgets buttons Unity has destroyed, so the table does not grow across scenes.
        private void Prune()
        {
            List<Button>? gone = null;
            foreach (var pair in _hooked)
                if (pair.Key == null) (gone ??= new List<Button>()).Add(pair.Key);
            if (gone == null) return;
            foreach (var button in gone) _hooked.Remove(button);
        }
    }
}
