#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace Immutable.Audience.Unity
{
    // One source per UI system. Each lives in its own assembly, compiled only
    // when that system is in the project, so the SDK builds without either.
    internal interface IButtonClickSource
    {
        void AttachAll();
        void AttachScene(Scene scene);
        void DetachAll();
    }

    // Hooks UI buttons while the ButtonClicks group is on. Does nothing, and
    // costs nothing, when it is off.
    [Preserve]
    internal static class ButtonClickCapture
    {
        private const string DontDestroyOnLoadSceneName = "DontDestroyOnLoad";

        private static readonly List<IButtonClickSource> Sources = new List<IButtonClickSource>();
        private static volatile bool _active;
        // Start was requested off the main thread before a context to post to existed.
        private static volatile bool _startPending;
        private static int _mainThreadId;
        private static SynchronizationContext? _mainContext;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Sources.Clear();
            _active = false;
            _startPending = false;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _mainContext = null;
        }

        // Unity applies a scene's changes on the main thread, so the main
        // context is only known once something has run there.
        internal static void CaptureMainContext()
        {
            if (_mainContext == null && Thread.CurrentThread.ManagedThreadId == _mainThreadId)
                _mainContext = SynchronizationContext.Current;
        }

        internal static void Register(IButtonClickSource source)
        {
            CaptureMainContext();
            Sources.Add(source);
        }

        internal static void Start() => RunOnMainThread(StartOnMainThread, pending: true);

        internal static void Stop() => RunOnMainThread(StopOnMainThread, pending: false);

        // Called from the scene hook, which is already on the main thread.
        internal static void OnSceneLoaded(Scene scene)
        {
            CaptureMainContext();
            if (_startPending)
            {
                _startPending = false;
                StartOnMainThread();
                return;
            }
            if (!_active) return;
            foreach (var source in Sources)
            {
                try { source.AttachScene(scene); }
                catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
            }
        }

        // A click with no name is dropped by the core. The label text is never read.
        // The owner is the button's GameObject, which says which scene it is on.
        internal static void Report(string? elementId, GameObject? owner)
        {
            if (!_active) return;
            try { ImmutableAudience.OnButtonClicked(elementId, AutocaptureGroups.ButtonElementType, SceneNameOf(owner)); }
            catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
        }

        // Objects kept with DontDestroyOnLoad sit in a pseudo-scene of that name,
        // which says nothing about the screen, so they report the active scene.
        private static string? SceneNameOf(GameObject? owner)
        {
            var scene = owner != null ? owner.scene : default;
            if (!scene.IsValid() || scene.name == DontDestroyOnLoadSceneName) scene = SceneManager.GetActiveScene();
            return string.IsNullOrEmpty(scene.name) ? null : scene.name;
        }

        private static void StartOnMainThread()
        {
            if (!ImmutableAudience.IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks)) return;
            _active = true;
            foreach (var source in Sources)
            {
                try { source.AttachAll(); }
                catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
            }
        }

        private static void StopOnMainThread()
        {
            _active = false;
            _startPending = false;
            foreach (var source in Sources)
            {
                try { source.DetachAll(); }
                catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
            }
        }

        // Init and Shutdown can be called from any thread, and Unity's UI
        // objects can only be touched on the main one.
        private static void RunOnMainThread(Action action, bool pending)
        {
            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
            {
                action();
                return;
            }

            var context = _mainContext;
            if (context != null) context.Post(_ => action(), null);
            else if (pending) _startPending = true;
        }
    }
}
