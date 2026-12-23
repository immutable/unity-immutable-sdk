#nullable enable

using System;
using System.Threading;
using Immutable.Audience;
#if UNITY_ANDROID && AUDIENCE_MOBILE_ATTRIBUTION
using UnityEngine;
#endif

namespace Immutable.Audience.Unity.Mobile
{
    /// <summary>
    /// Reads gaid + limitAdTracking via AdvertisingIdClient on every launch. Google
    /// requires the call run off the main thread and says not to cache the value, so
    /// it runs on a dedicated worker, is handed straight to Core and is never saved.
    /// </summary>
    internal static class GAIDBridge
    {
        // Test seam.
        internal static Action<Action<AdIdReading?>> StartReadImpl = StartReadNative;

        // onDone is called once, on the worker thread, with null when the read failed.
        internal static void StartRead(Action<AdIdReading?> onDone) => StartReadImpl(onDone);

#if UNITY_ANDROID && AUDIENCE_MOBILE_ATTRIBUTION
        private static void StartReadNative(Action<AdIdReading?> onDone)
        {
            // Dedicated Thread (not ThreadPool) so Attach/Detach pair on the
            // same one-shot worker. ThreadPool reuse strands JVM state.
            var thread = new Thread(() => ReadOnWorkerThread(onDone))
            {
                IsBackground = true,
                Name = "Audience.GAIDRead",
            };
            thread.Start();
        }

        private static void ReadOnWorkerThread(Action<AdIdReading?> onDone)
        {
            AdIdReading? result = null;
            try
            {
                // Unity 2021 does not auto-attach managed threads to the JVM;
                // first JNI call segfaults libunity.so without this.
                AndroidJNI.AttachCurrentThread();
                try
                {
                    using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                    using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
                    using (var clientClass = new AndroidJavaClass("com.google.android.gms.ads.identifier.AdvertisingIdClient"))
                    using (var info = clientClass.CallStatic<AndroidJavaObject>("getAdvertisingIdInfo", activity))
                    {
                        var gaid = info.Call<string>("getId");
                        var limit = info.Call<bool>("isLimitAdTrackingEnabled");
                        // Google still hands the id back under opt-out; never pass it on.
                        result = new AdIdReading(limit ? null : gaid, limit);
                    }
                }
                finally
                {
                    // After using-block disposal (DeleteGlobalRef needs an
                    // attached thread); detaching first would crash dispose.
                    AndroidJNI.DetachCurrentThread();
                }
            }
            catch (Exception ex)
            {
                // Play Services missing, network, or user disabled ads.
                Log.Warn(AudienceLogs.GAIDFetchThrew(ex));
            }

            try { onDone(result); }
            catch (Exception ex) { Log.Warn(AudienceLogs.GAIDFetchThrew(ex)); }
        }
#else
        private static void StartReadNative(Action<AdIdReading?> onDone)
        {
            // Editor / non-Android / define off: nothing to read.
            onDone(null);
        }
#endif
    }
}
