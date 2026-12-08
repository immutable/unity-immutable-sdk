#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Immutable.Audience.Unity.Mobile;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

[assembly: AlwaysLinkAssembly]

namespace Immutable.Audience.Unity
{
    [Preserve]
    internal static class AudienceUnityHooks
    {
        // Captured at SubsystemRegistration so the Install Referrer provider
        // (called from ImmutableAudience.Init on whatever thread the user
        // invokes it from) can read it without touching
        // Application.persistentDataPath off the main thread.
        private static string? _persistentDataPath;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Install()
        {
            // First, so a throw further down cannot leave Editor events unmarked.
            InstallTestModeResolver(Application.isEditor);

            ImmutableAudience.ResetState();

            // Avoid stacked subscriptions on reload.
            Application.quitting -= ImmutableAudience.Shutdown;
            Application.quitting += ImmutableAudience.Shutdown;

            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;

            ImmutableAudience.ButtonCaptureStart = ButtonClickCapture.Start;
            ImmutableAudience.ButtonCaptureStop = ButtonClickCapture.Stop;

            _persistentDataPath = Application.persistentDataPath;
            ImmutableAudience.DefaultPersistentDataPathProvider = () => Application.persistentDataPath;

            // Set before the collectors below run so a collector failure logs via Debug.Log, not Console.WriteLine.
            if (Log.Writer == null) Log.Writer = Debug.Log;
            if (Log.ErrorWriter == null) Log.ErrorWriter = Debug.LogError;

            // Captured once on main thread; ReadOnlyDictionary blocks downstream mutation.
            // Each collector is isolated so one throwing can't block the other's provider or abort Install().
            IReadOnlyDictionary<string, object> launchProps;
            try
            {
                launchProps = new ReadOnlyDictionary<string, object>(DeviceCollector.CollectGameLaunchProperties());
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.LaunchPropertiesCollectionFailed(ex));
                launchProps = new ReadOnlyDictionary<string, object>(new Dictionary<string, object>());
            }
            ImmutableAudience.LaunchContextProvider = () => launchProps;

            IReadOnlyDictionary<string, object> contextProps;
            try
            {
                contextProps = new ReadOnlyDictionary<string, object>(DeviceCollector.CollectContext());
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.ContextCollectionFailed(ex));
                contextProps = new ReadOnlyDictionary<string, object>(new Dictionary<string, object>());
            }
            ImmutableAudience.ContextProvider = () => contextProps;

#if UNITY_IOS && !UNITY_EDITOR && AUDIENCE_MOBILE_ATTRIBUTION
            ImmutableAudience.MobileAttributionProvider = () => SkanRegistration.RegisterIfFirstLaunch();
            ImmutableAudience.MobileAttributionContextProvider = includeAdIds => AttributionContext.Capture(includeAdIds);
            ImmutableAudience.TrackingAuthorizationRequestProvider = () => ATTBridge.RequestAsync();
            ImmutableAudience.MobileATTStatusProvider = () => ATTBridge.GetStatus();
            ImmutableAudience.MobileIDFAProvider = () => ATTBridge.GetIDFA();
#endif

#if UNITY_ANDROID && !UNITY_EDITOR && AUDIENCE_MOBILE_ATTRIBUTION
            // Gated on the define so a build that disables attribution at
            // compile time can't read a stale cache file left over from a prior
            // install where the define was on. The referrer fetch is a no-op
            // without the define, so only a stale cache could be read.
            ImmutableAudience.MobileInstallReferrerProvider = ProvideInstallReferrer;
            ImmutableAudience.MobileAttributionContextProvider = ProvideAndroidAttributionContext;
#endif

            UnityLifecycleBridge.EnsureExists();
        }

        // Editor runs are never real players, so they are always test traffic.
        // isEditor is passed in, not read here, so tests can pose as a build.
        internal static void InstallTestModeResolver(bool isEditor) =>
            ImmutableAudience.TestModeResolver = testMode => testMode || isEditor;

        // A throw in either scene hook would stop the handlers after ours, including the game's own.
        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try { ImmutableAudience.OnSceneLoaded(scene.name, mode == LoadSceneMode.Additive, scene.handle); }
            catch (Exception ex) { Log.Warn(AudienceLogs.SceneHookThrew(ex)); }

            try { ButtonClickCapture.OnSceneLoaded(scene); }
            catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
        }

        private static void OnSceneUnloaded(Scene scene)
        {
            try { ImmutableAudience.OnSceneUnloaded(scene.handle); }
            catch (Exception ex) { Log.Warn(AudienceLogs.SceneHookThrew(ex)); }
        }

        // Warms the install referrer cache for the next launch and returns
        // the currently cached value if any. Returns null on first launch
        // (cache miss while async fetch is in flight) or when the device
        // reports no referrer for this install. Exceptions propagate to
        // ImmutableAudience.Init's MobileInstallReferrerProviderThrew handler.
        private static string? ProvideInstallReferrer()
        {
            var path = _persistentDataPath;
            if (string.IsNullOrEmpty(path)) return null;

            InstallReferrerBridge.EnsureFetchStarted(path!);
            return InstallReferrerBridge.GetCachedInstallReferrer(path!);
        }

#if UNITY_ANDROID && !UNITY_EDITOR && AUDIENCE_MOBILE_ATTRIBUTION
        // At Full, kicks off a background GAID fetch for the next launch (Google
        // requires getAdvertisingIdInfo run off the main thread) and returns
        // whatever was cached by the previous launch. First launch returns
        // an empty dict; launch #2+ ships gaid + gaidLimitAdTracking. Below Full
        // it starts no fetch and reads no cache. Exceptions propagate to
        // ImmutableAudience.Init's MobileAttributionContextProviderThrew handler.
        private static IReadOnlyDictionary<string, object>? ProvideAndroidAttributionContext(bool includeAdIds)
        {
            var path = _persistentDataPath;
            if (!includeAdIds || string.IsNullOrEmpty(path)) return AttributionContext.Capture(includeAdIds: false);

            GAIDBridge.EnsureFetchStarted(path!);
            return AttributionContext.Capture(includeAdIds: true, path);
        }
#endif
    }
}
