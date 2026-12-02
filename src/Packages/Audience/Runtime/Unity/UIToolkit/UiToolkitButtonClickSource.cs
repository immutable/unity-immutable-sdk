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

        // Which document owns a root element, so a click can name its scene with no
        // scan. A document added after the SDK started is not here until the next
        // scene load, and its buttons report the active scene.
        private static readonly Dictionary<VisualElement, UIDocument> Documents =
            new Dictionary<VisualElement, UIDocument>();

        private readonly List<WeakReference<VisualElement>> _hooked = new List<WeakReference<VisualElement>>();
        private readonly List<UIDocument> _found = new List<UIDocument>();

        public void AttachAll()
        {
            PruneDocuments();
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
            PruneDocuments();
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
            Documents.Clear();
        }

        // The panel's root sees every document on it, including ones added later.
        private void Hook(UIDocument document)
        {
            var root = document.rootVisualElement;
            if (root == null) return;
            Documents[root] = document;
            var target = root.panel?.visualTree ?? root;

            _hooked.RemoveAll(weak => !weak.TryGetTarget(out _));
            foreach (var weak in _hooked)
                if (weak.TryGetTarget(out var known) && known == target) return;

            target.RegisterCallback(OnClick, TrickleDown.TrickleDown);
            target.RegisterCallback(OnSubmit, TrickleDown.TrickleDown);
            _hooked.Add(new WeakReference<VisualElement>(target));
        }

        // Forgets documents Unity has destroyed or whose root it has since rebuilt.
        private static void PruneDocuments()
        {
            List<VisualElement>? stale = null;
            foreach (var pair in Documents)
                if (pair.Value == null || pair.Value.rootVisualElement != pair.Key)
                    (stale ??= new List<VisualElement>()).Add(pair.Key);
            if (stale == null) return;
            foreach (var root in stale) Documents.Remove(root);
        }

        // A click lands on the label inside a button as often as on the button.
        // The same walk finds the document, which says which scene the button is on.
        private static void Report(IEventHandler? target)
        {
            Button? button = null;
            UIDocument? document = null;
            for (var element = target as VisualElement; element != null; element = element.parent)
            {
                if (button == null && element is Button found) button = found;
                if (document == null && Documents.TryGetValue(element, out var owner)) document = owner;
            }
            if (button == null) return;
            ButtonClickCapture.Report(button.name, document != null ? document.gameObject : null);
        }
    }
}
