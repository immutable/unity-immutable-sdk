#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;
using UnityEngine.UIElements;

[assembly: AlwaysLinkAssembly]

namespace Immutable.Audience.Unity.UIToolkit
{
    // One trickle-down callback on each panel sees every click and submit, so
    // buttons made later are covered with no scan. The callbacks are static
    // delegates, which keeps them safe under IL2CPP and lets them be removed.
    [Preserve]
    internal sealed class UiToolkitButtonClickSource : IButtonClickSource
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() => ButtonClickCapture.Register(new UiToolkitButtonClickSource());

        private static readonly EventCallback<ClickEvent> OnClick = evt => Report(evt.target);
        // Keyboard and gamepad presses raise a submit on the focused button, not a click.
        private static readonly EventCallback<NavigationSubmitEvent> OnSubmit = evt => Report(evt.target);

        private readonly List<WeakReference<VisualElement>> _hooked = new List<WeakReference<VisualElement>>();
        private readonly List<UIDocument> _found = new List<UIDocument>();

        public void AttachAll()
        {
#if UNITY_2023_1_OR_NEWER
            var documents = UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsSortMode.None);
#else
            var documents = UnityEngine.Object.FindObjectsOfType<UIDocument>();
#endif
            foreach (var document in documents) Hook(document);
        }

        public void AttachScene(Scene scene)
        {
            if (!scene.isLoaded) return;
            foreach (var root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(true, _found);
                foreach (var document in _found) Hook(document);
            }
            _found.Clear();
        }

        public void DetachAll()
        {
            foreach (var weak in _hooked)
            {
                if (!weak.TryGetTarget(out var element)) continue;
                element.UnregisterCallback(OnClick, TrickleDown.TrickleDown);
                element.UnregisterCallback(OnSubmit, TrickleDown.TrickleDown);
            }
            _hooked.Clear();
        }

        // The panel's root sees every document on it, including ones added later.
        private void Hook(UIDocument document)
        {
            var root = document.rootVisualElement;
            if (root == null) return;
            var target = root.panel?.visualTree ?? root;

            _hooked.RemoveAll(weak => !weak.TryGetTarget(out _));
            foreach (var weak in _hooked)
                if (weak.TryGetTarget(out var known) && known == target) return;

            target.RegisterCallback(OnClick, TrickleDown.TrickleDown);
            target.RegisterCallback(OnSubmit, TrickleDown.TrickleDown);
            _hooked.Add(new WeakReference<VisualElement>(target));
        }

        // A click lands on the label inside a button as often as on the button.
        private static void Report(IEventHandler? target)
        {
            var element = target as VisualElement;
            while (element != null && !(element is Button)) element = element.parent;
            if (element != null) ButtonClickCapture.Report(element.name);
        }
    }
}
