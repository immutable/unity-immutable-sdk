#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Immutable.Audience
{
    /// <summary>
    /// Entry point for the Immutable Audience SDK.
    /// </summary>
    public static class ImmutableAudience
    {
        // Reference fields are written inside _initLock; readers check the
        // `volatile _initialized` flag first so they never see a half-initialised state.
        // _state (consent level + userId) and _session are volatile so a write
        // on one thread is visible on any other. Every _state write happens
        // under _initLock so level and userId always move together. Callers
        // never observe (Anonymous, oldUserId).
        //
        // Init / Shutdown / Reset / SetConsent hold _initLock only to flip state
        // and capture references; they release the lock before running blocking
        // teardown (Session.Dispose, timer drain, queue shutdown, transport
        // flush, disposes). This keeps the hold time to nanoseconds so a caller
        // arriving on a different thread is not stranded behind those budgets.
        private static AudienceConfig? _config;
        private static DiskStore? _store;
        private static EventQueue? _queue;
        private static HttpTransport? _transport;
        private static HttpClient? _controlClient;
        private static volatile ConsentSyncQueue? _consentSync;
        private static CancellationTokenSource? _shutdownCancellationSource;
        private static Timer? _sendTimer;
        private static volatile ConsentState _state = ConsentState.None;
        private static volatile bool _initialized;
        private static readonly object _initLock = new object();

        // Gate against overlapping timer ticks (Timer callbacks run on independent ThreadPool threads).
        private static int _sendInFlight;

        // Passport IDs are "<connection>|<id>" (e.g. "email|abc123", "google-oauth2|123")
        // or, for some accounts, a bare UUID with no connection prefix.
        // Not RegexOptions.Compiled: that needs Reflection.Emit, unavailable under IL2CPP/AOT.
        private static readonly Regex PassportIdPattern = new(@"^[^|]+\|[^|]+$");

        private static readonly Regex PassportUuidPattern = new(
            @"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
            RegexOptions.IgnoreCase);

        // volatile: assigned on the Unity main thread at SubsystemRegistration,
        // read from the drain thread in Track / Identify paths.
        // The assignments happen before any event can fire in practice, but
        // volatile documents the cross-thread publish contract explicitly.
        internal static volatile Func<string>? DefaultPersistentDataPathProvider;
        internal static volatile Func<IReadOnlyDictionary<string, object>>? LaunchContextProvider;
        internal static volatile Func<IReadOnlyDictionary<string, object>>? ContextProvider;

        // Maps config.TestMode to the value stamped on events. Set by the Unity
        // layer so it can force test traffic for Editor runs; null in pure-C#
        // environments, where config.TestMode is used as is.
        internal static volatile Func<bool, bool>? TestModeResolver;

        // Called during Init when config.EnableMobileAttribution is true.
        // Returns true on first SKAN registration, null if already done or not applicable.
        // Set by the Unity layer; null in pure-C# environments.
        internal static volatile Func<bool?>? MobileAttributionProvider;

        // Called during Init when config.EnableMobileAttribution is true. The argument
        // is true only at Full consent: below it the provider must read no advertising
        // id (idfa, gaid) and start no fetch, and returns only the ATT status.
        // Returns the context to merge into game_launch properties. Set by the Unity layer.
        internal static volatile Func<bool, IReadOnlyDictionary<string, object>?>? MobileAttributionContextProvider;

        // Called during Init at Full when config.EnableMobileAttribution is true. Starts a fresh
        // read of the Android advertising id on a background thread and calls the callback once
        // with the result, or null when the read failed. game_launch is held until then (see
        // Constants.GameLaunchAdIdWaitMs). Set by the Unity layer on Android; null elsewhere.
        internal static volatile Action<Action<AdIdReading?>>? MobileAdIdReadProvider;

        // The wait is a field so tests can shorten it.
        internal static int GameLaunchAdIdWaitMs = Constants.GameLaunchAdIdWaitMs;

        private static HeldGameLaunch? _heldLaunch;

        // Backs RequestTrackingAuthorizationAsync. Set by the Unity layer to
        // ATTBridge.RequestAsync; null in pure-C# environments and on
        // non-iOS platforms (the public API resolves to NotDetermined).
        internal static volatile Func<Task<int>>? TrackingAuthorizationRequestProvider;

        // Called during Init when config.EnableMobileAttribution is true and consent is Full.
        // Returns the cached Android Play Install Referrer string, or null if
        // not yet cached (first launch, async fetch may complete after
        // game_launch fires) or none exists for this install. Set by the Unity
        // layer; null in pure-C# environments and on non-Android platforms.
        internal static volatile Func<string?>? MobileInstallReferrerProvider;

        // Tests set this to run code between a retry's deletes and its save, as a sender thread could.
        internal static volatile Action? RetryDeletedForTesting;

        // Returns the current iOS ATT status int (0=notDetermined, 1=restricted,
        // 2=denied, 3=authorized). Read at Init for tracking_authorization_changed
        // detection; OnResume does not call it. Set by the Unity layer on iOS; null elsewhere.
        internal static volatile Func<int?>? MobileATTStatusProvider;

        // Returns the IDFA string when ATT is authorized. Included in
        // tracking_authorization_changed only when transitioning to authorized
        // with Full consent. Set by the Unity layer on iOS; null elsewhere.
        internal static volatile Func<string?>? MobileIDFAProvider;

        // Start and stop the Unity button hooks. Set by the Unity layer, which
        // marshals to the main thread; null in pure-C# environments. Start runs
        // at Init only when the ButtonClicks group is on.
        internal static volatile Action? ButtonCaptureStart;
        internal static volatile Action? ButtonCaptureStop;

        // Active session. Created at Init (or on upgrade from None) and disposed
        // on Shutdown or SetConsent(None). Volatile so OnPause/OnResume see
        // assignments from SetConsent without taking _initLock.
        private static volatile Session? _session;

        // Switches, consent minimums, caps and sampling for automatic events.
        private static volatile AutocaptureLimiter? _autocapture;

        // Current screen and open additive scenes. Fed before Init too, so
        // previous scene names stay right.
        private static volatile SceneTracker _scenes = new SceneTracker();

        // first_launch and app_updated decided at Init while consent was too low.
        private static readonly PendingAutocapture _pendingAutocapture = new PendingAutocapture();

        /// <summary>
        /// True between <see cref="Init"/> and <see cref="Shutdown"/>.
        /// </summary>
        public static bool Initialized => _initialized;

        /// <summary>
        /// The consent level the SDK is currently honouring.
        /// </summary>
        /// <seealso cref="SetConsent"/>
        public static ConsentLevel CurrentConsent => _state.Level;

        /// <summary>
        /// The user ID from the most recent
        /// <see cref="Identify(string, IdentityType, Dictionary{string, object})"/>
        /// call.
        /// </summary>
        /// <remarks>
        /// Null after <see cref="Reset"/> or when consent is below
        /// <see cref="ConsentLevel.Full"/>.
        /// </remarks>
        public static string? UserId => _state.UserId;

        /// <summary>
        /// The identity provider from the most recent
        /// <see cref="Identify(string, IdentityType, Dictionary{string, object})"/>
        /// call.
        /// </summary>
        /// <remarks>
        /// Null after <see cref="Reset"/> or when consent is below
        /// <see cref="ConsentLevel.Full"/>.
        /// </remarks>
        public static IdentityType? CurrentIdentityType => _state.IdentityType;

        /// <summary>
        /// An anonymous, persistent ID for this device.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="SessionId"/> (rotates per session) and
        /// <see cref="UserId"/> (identifies the player), this stays stable
        /// across sessions. <see cref="Reset"/> and <see cref="SetConsent"/>
        /// with <see cref="ConsentLevel.None"/> wipe it. Null while consent
        /// is None.
        /// </remarks>
        public static string? AnonymousId
        {
            get
            {
                if (!_initialized) return null;
                var config = _config;
                if (config == null || !_state.Level.CanTrack()) return null;
                // PersistentDataPath is validated non-null in Init; compiler can't propagate that.
                return Identity.Get(config.PersistentDataPath!);
            }
        }

        /// <summary>
        /// A stable per-device ID that survives <see cref="Reset"/> (logout).
        /// </summary>
        /// <remarks>
        /// Generated once on first init at Anonymous+ consent and persisted across launches.
        /// Survives <see cref="Reset"/> so the CDP can resolve a returning player without a
        /// re-identify. Wiped on <see cref="ConsentLevel.None"/> (opt-out). App-generated UUID,
        /// not a hardware fingerprint. Null while consent is None.
        /// </remarks>
        public static string? DeviceId
        {
            get
            {
                if (!_initialized) return null;
                var config = _config;
                var level = _state.Level;
                if (config == null || !level.CanTrack()) return null;
                return Identity.GetOrCreateDeviceId(config.PersistentDataPath!, level);
            }
        }

        /// <summary>
        /// The current session's ID.
        /// </summary>
        /// <remarks>
        /// A new ID is assigned at <see cref="Init"/>, at <see cref="Reset"/>,
        /// and when the app resumes after the previous session has timed
        /// out. Null while consent is None.
        /// </remarks>
        public static string? SessionId => _session?.SessionId;

        /// <summary>
        /// Number of unsent events, in memory and on disk.
        /// </summary>
        /// <remarks>
        /// A file on disk that is never sent is not counted: one an erase could not
        /// delete, or one that was sent but could not be deleted afterwards.
        /// </remarks>
        public static int QueueSize
        {
            get
            {
                // Fence off the volatile _initialized load first, matching
                // the protocol documented on the reference fields. Without
                // this, a weak-memory-order reader could observe
                // _initialized=true but _queue/_store still null; the ?.
                // short-circuits to 0 in that case, but the inconsistency
                // would break the protocol the file claims to follow.
                if (!_initialized) return 0;
                var queue = _queue;
                var store = _store;
                var memory = queue?.InMemoryCount ?? 0;
                var disk = store?.Count() ?? 0;
                return memory + disk;
            }
        }

        /// <summary>
        /// Starts the SDK. Call once at launch.
        /// </summary>
        /// <param name="config">
        /// SDK configuration. <see cref="AudienceConfig.PublishableKey"/> is required.
        /// </param>
        public static void Init(AudienceConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrEmpty(config.PublishableKey))
                throw new ArgumentException("PublishableKey is required", nameof(config));

            if (string.IsNullOrEmpty(config.PersistentDataPath))
                config.PersistentDataPath = DefaultPersistentDataPathProvider?.Invoke();
            if (string.IsNullOrEmpty(config.PersistentDataPath))
                throw new ArgumentException("PersistentDataPath is required", nameof(config));

            // Normalize casing so dashboards aggregate consistently. The
            // DistributionPlatforms constants ship lowercase; a studio that
            // passes "Steam" or "STEAM" would otherwise split rows from
            // constant-using studios in the same project.
            if (!string.IsNullOrEmpty(config.DistributionPlatform))
                config.DistributionPlatform = config.DistributionPlatform.ToLowerInvariant();

            ConsentLevel consentAtInit;
            ConsentLevel? persistedConsent;
            Session? sessionToStart;
            bool hadPriorState;
            ConsentSyncQueue consentSync;
            EraseMarker? eraseLeftBehind = null;
            var eraseRecordSaved = true;
            lock (_initLock)
            {
                if (_initialized)
                {
                    Log.Warn(AudienceLogs.InitCalledTwice);
                    return;
                }

                _config = config;
                _autocapture = new AutocaptureLimiter(config.Autocapture);
                // Before the DiskStore below creates the SDK folder.
                hadPriorState = AppVersionTracker.HadPriorState(config.PersistentDataPath!);
                Log.Enabled = config.Debug;
                // Persisted consent overrides the config default (prior downgrade survives restart).
                persistedConsent = ConsentStore.Load(config.PersistentDataPath);
                var initialLevel = persistedConsent ?? config.Consent;
                _state = new ConsentState(initialLevel, null, null);
                if (initialLevel < AutocaptureGroups.MinimumConsent(AutocaptureGroup.Scenes)) _scenes.Reset();

                _store = new DiskStore(config.PersistentDataPath);
                ConsentSyncQueue.BeginRun();
                // Files an earlier erase could not delete are tried again before anything can be sent. No
                // identity file may exist at a saved None, marker or not. Other queued events are left alone.
                eraseLeftBehind = RetryPendingErase(
                    config.PersistentDataPath!, _store, null, persistedConsent == ConsentLevel.None, out eraseRecordSaved);
                _queue = new EventQueue(_store, config.FlushIntervalSeconds, config.FlushSize);
                _transport = new HttpTransport(_store, config.PublishableKey, config.BaseUrl, config.OnError, config.HttpHandler);
                _controlClient = config.HttpHandler != null
                    ? new HttpClient(config.HttpHandler, disposeHandler: false)
                    : new HttpClient();
                _controlClient.Timeout = TimeSpan.FromSeconds(Constants.ControlPlaneRequestTimeoutSeconds);
                _shutdownCancellationSource = new CancellationTokenSource();
                consentSync = new ConsentSyncQueue(
                    config.PersistentDataPath!,
                    _controlClient,
                    Constants.ConsentUrl(config.BaseUrl),
                    config.PublishableKey,
                    (code, message) => NotifyErrorCallback(config.OnError, code, message),
                    _shutdownCancellationSource.Token);
                _consentSync = consentSync;

                // Disk → network timer. EventQueue owns the separate memory → disk drain.
                var sendIntervalMs = Math.Max(1, config.FlushIntervalSeconds) * 1000;
                _sendTimer = new Timer(_ => SendBatch(), null, sendIntervalMs, sendIntervalMs);

                _initialized = true;

                // Snapshot so a racing SetConsent(None) can't drop the launch event.
                consentAtInit = initialLevel;

                // Session created under the lock; Start() deferred until after
                // release because session_start → Track takes its own locks.
                if (initialLevel.CanTrack())
                    _session = new Session(TrackFromSession);

                // Captured reference: a later SetConsent(None) may dispose this
                // Session (Start then no-ops on _disposed). Either way no duplicate
                // session_start and no post-revocation leak.
                sessionToStart = _session;
            }

            if (eraseLeftBehind != null)
                NotifyErrorCallback(config.OnError, AudienceErrorCode.EraseFailed,
                    RetryFailedMessage(eraseLeftBehind, eraseRecordSaved));

            // Consent calls an earlier run could not deliver (offline opt-out, quit mid-request).
            consentSync.Resume();

            // Only the persisted level: config.Consent is often None until the
            // game's consent screen has loaded, and that is not a withdrawal.
            if (persistedConsent.HasValue && persistedConsent.Value < ConsentLevel.Full)
            {
                var adIdsLeft = new EraseMarker();
                CachedAdIds.DeleteForLevel(config.PersistentDataPath!, persistedConsent.Value, adIdsLeft);
                // The retry above already reported the ones it listed.
                if (eraseLeftBehind != null) adIdsLeft.AdIdFiles.ExceptWith(eraseLeftBehind.AdIdFiles);
                if (!adIdsLeft.IsEmpty)
                {
                    var recordSaved = EraseMarker.Add(config.PersistentDataPath!, adIdsLeft);
                    NotifyErrorCallback(config.OnError, AudienceErrorCode.EraseFailed,
                        EraseFailedMessage("Init", adIdsLeft, recordSaved));
                }
            }

            // session_start fires before game_launch so the wire stream
            // shows the new sessionId ahead of the launch event.
            sessionToStart?.Start();

            // Consent gate before invoking attribution providers. SKAN registration and
            // the ATT status read need Anonymous. The advertising ids (IDFA, Android
            // advertising id, install referrer) are read and fetched only at Full, so
            // below it the providers touch none of them.
            bool? skanRegistered = null;
            IReadOnlyDictionary<string, object>? attributionContext = null;
            string? installReferrer = null;
            Action<Action<AdIdReading?>>? adIdReader = null;
            if (config.EnableMobileAttribution && consentAtInit.CanTrack())
            {
                var includeAdIds = consentAtInit.CanIdentify();

                try { skanRegistered = MobileAttributionProvider?.Invoke(); }
                catch (Exception ex) { Log.Warn(AudienceLogs.MobileAttributionProviderThrew(ex)); }

                try { attributionContext = MobileAttributionContextProvider?.Invoke(includeAdIds); }
                catch (Exception ex) { Log.Warn(AudienceLogs.MobileAttributionContextProviderThrew(ex)); }

                if (includeAdIds)
                {
                    try { installReferrer = MobileInstallReferrerProvider?.Invoke(); }
                    catch (Exception ex) { Log.Warn(AudienceLogs.MobileInstallReferrerProviderThrew(ex)); }

                    adIdReader = MobileAdIdReadProvider;
                }
            }

            FireGameLaunch(config, consentAtInit, skanRegistered, attributionContext, adIdReader);
            FireAppVersionEvents(config, hadPriorState);
            TryIdentifySteamUser();
            TryIdentifyEpicUser();

            CheckAndFireAttStatusChanged(config, consentAtInit);

            // Fires once per install. installReferrer lands asynchronously
            // from Google Play Services; on the first launch the cache is
            // usually still empty when game_launch fires, so we ship a
            // dedicated event after Init when the value first becomes
            // observable. Idempotent across launches via an on-disk marker.
            // installReferrer encodes campaign attribution source, same privacy
            // class as userId. Only ship at Full; don't write the sent marker
            // at Anonymous so a later consent upgrade can fire the event.
            if (!string.IsNullOrEmpty(installReferrer) && consentAtInit.CanIdentify())
                FireInstallReferrerReceivedOnce(config, installReferrer!);

            StartButtonCapture();
        }

        // Pause/Resume hooks for the Unity lifecycle bridge.
        // Internal; reached via InternalsVisibleTo from the Unity assembly.
        internal static void OnPause()
        {
            if (!_initialized) return;
            ReleaseHeldLaunch();
            _session?.Pause();
        }

        internal static void OnResume()
        {
            if (!_initialized) return;
            _session?.Resume();
        }

        // Scene hooks for the Unity layer. The handle tells apart two loaded
        // scenes that share a name.
        internal static void OnSceneLoaded(string? sceneName, bool additive, int handle = 0)
        {
            // Below the group's minimum consent a scene is not remembered, so it can never
            // surface in a later event. Before Init consent is unknown: the scene is kept
            // and Init forgets it if consent turns out to be too low.
            if (_initialized && _state.Level < AutocaptureGroups.MinimumConsent(AutocaptureGroup.Scenes)) return;

            var name = sceneName ?? string.Empty;
            var previous = _scenes.RecordLoad(name, additive);

            var properties = new Dictionary<string, object>
            {
                ["scene_name"] = name,
                ["load_mode"] = additive ? "additive" : "single",
            };
            if (previous != null) properties["previous_scene_name"] = previous;

            if (TrackAutocapture(AutocaptureGroup.Scenes, AutocaptureGroups.SceneLoaded, properties) && additive)
                _scenes.TrackAdditive(handle, name);
        }

        // Only a scene whose additive load was reported gets an unload event.
        internal static void OnSceneUnloaded(int handle = 0)
        {
            if (!_scenes.TryRecordUnload(handle, out var name)) return;

            TrackAutocapture(AutocaptureGroup.Scenes, AutocaptureGroups.SceneUnloaded, new Dictionary<string, object>
            {
                ["scene_name"] = name,
                ["load_mode"] = "additive",
            });
        }

        // True while the SDK is running with the group's switch on. The Unity
        // hooks check it so a switched-off group costs nothing.
        internal static bool IsAutocaptureEnabled(AutocaptureGroup group) =>
            _initialized && _autocapture?.IsEnabled(group) == true;

        // Button hook for the Unity layer. A click with no name says nothing
        // about which button it was, so it is skipped and does not spend the cap.
        // The scene tells apart generic names such as Back that repeat across screens.
        internal static void OnButtonClicked(string? elementId, string elementType, string? sceneName = null)
        {
            if (!_initialized || string.IsNullOrEmpty(elementId)) return;

            var properties = new Dictionary<string, object>
            {
                ["element_id"] = elementId!,
                ["element_type"] = elementType,
            };
            if (!string.IsNullOrEmpty(sceneName)) properties["scene_name"] = sceneName!;
            TrackAutocapture(AutocaptureGroup.ButtonClicks, AutocaptureGroups.ButtonClicked, properties);
        }

        private static void StartButtonCapture()
        {
            var start = ButtonCaptureStart;
            if (start == null || !IsAutocaptureEnabled(AutocaptureGroup.ButtonClicks)) return;
            try { start(); }
            catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
        }

        private static void StopButtonCapture()
        {
            var stop = ButtonCaptureStop;
            if (stop == null) return;
            try { stop(); }
            catch (Exception ex) { Log.Warn(AudienceLogs.ButtonHookThrew(ex)); }
        }

        // Applies the group's switch, consent minimum, sampling and cap, then
        // takes the normal Track path. Returns true if the event was queued.
        private static bool TrackAutocapture(AutocaptureGroup group, string eventName, Dictionary<string, object>? properties)
        {
            if (!_initialized) return false;

            var state = _state;
            var config = _config;
            var limiter = _autocapture;
            if (config == null || limiter == null) return false;

            var sessionId = _session?.SessionId;
            var (allowed, firstTimeLimited) = limiter.TryAdmit(group, state.Level, sessionId);
            if (firstTimeLimited)
                Log.Debug(AudienceLogs.AutocaptureCapReached(eventName));
            if (!allowed) return false;

            if (Log.Enabled) Log.Debug(AudienceLogs.AutocaptureSent(eventName, properties));
            EnqueueTrackedEvent(eventName, properties, sessionId, state, config);
            return true;
        }

        // -----------------------------------------------------------------
        // Track
        // -----------------------------------------------------------------

        /// <summary>
        /// Sends a typed event. Prefer over the string overload for
        /// compile-time required-field validation.
        /// </summary>
        /// <param name="evt">The event to send. Must not be null, and <see cref="IEvent.EventName"/>
        /// must not be empty (both throw).</param>
        /// <exception cref="ArgumentException">
        /// One of Immutable's own built-in events (<see cref="Purchase"/>,
        /// <see cref="Progression"/>, etc.) is missing a required field.
        /// </exception>
        public static void Track(IEvent evt)
        {
            if (!_initialized) return;
            if (evt == null) throw new ArgumentNullException(nameof(evt), AudienceLogs.TrackIEventNull);

            var state = _state;
            if (!state.Level.CanTrack()) return;

            var config = _config;
            if (config == null) return;

            string eventName;
            Dictionary<string, object> properties;
            try
            {
                eventName = evt.EventName;
                properties = evt.ToProperties();
            }
            catch (Exception ex)
            {
                // See IBuiltInEvent: built-in events throw straight through.
                if (evt is IBuiltInEvent) throw;
                Log.Warn(AudienceLogs.TrackIEventThrew(evt.GetType().Name, ex));
                return;
            }

            if (string.IsNullOrEmpty(eventName))
                throw new ArgumentException(AudienceLogs.TrackIEventEmptyName(evt.GetType().Name), nameof(evt));

            WarnIfNameClashes(eventName, state.Level);

            // ToProperties returns a fresh dict per call, so no snapshot needed.
            EnqueueTrackedEvent(eventName, properties, _session?.SessionId, state, config);
        }

        /// <summary>
        /// Sends a custom event. For <c>purchase</c>, <c>progression</c>,
        /// <c>resource</c>, and <c>milestone_reached</c>, prefer the typed
        /// overload.
        /// </summary>
        /// <remarks>
        /// A name the SDK also sends itself (<c>game_launch</c>, <c>session_start</c>,
        /// <c>session_end</c>, <c>session_heartbeat</c>,
        /// <c>tracking_authorization_changed</c>, <c>install_referrer_received</c>,
        /// or an enabled autocapture group's events) logs one warning per name and is
        /// still sent, so both versions arrive.
        /// </remarks>
        /// <param name="eventName">The wire-format event name. Must not be empty (throws otherwise).</param>
        /// <param name="properties">Optional event properties.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="eventName"/> is empty, or is a reserved event
        /// (<c>purchase</c>, <c>progression</c>, <c>resource</c>,
        /// <c>achievement_unlocked</c>) missing one of its required properties.
        /// </exception>
        public static void Track(string eventName, Dictionary<string, object>? properties = null)
        {
            if (!_initialized) return;
            if (string.IsNullOrEmpty(eventName))
                throw new ArgumentException(AudienceLogs.TrackStringEmptyName, nameof(eventName));
            ValidateReservedEventProperties(eventName, properties);

            var state = _state;
            if (!state.Level.CanTrack()) return;

            var config = _config;
            if (config == null) return;

            WarnIfNameClashes(eventName, state.Level);

            EnqueueTrackedEvent(eventName, SnapshotCallerDict(properties), _session?.SessionId, state, config);
        }

        // Only a game's own Track calls come through here. The SDK's own events
        // (TrackAutocapture, TrackSdkEvent, TrackFromSession) enqueue directly, so
        // they never warn. The event is still sent.
        private static void WarnIfNameClashes(string eventName, ConsentLevel level)
        {
            var limiter = _autocapture;
            if (limiter == null) return;

            if (limiter.TryNoteNameClash(eventName, level, out var group))
                Log.Warn(AudienceLogs.TrackNameClash(eventName, group));
            else if (limiter.TryNoteBuiltInClash(eventName, level))
                Log.Warn(AudienceLogs.TrackBuiltInNameClash(eventName));
        }

        // Track(string) without the name clash warning, for events the SDK
        // sends itself under a built-in name.
        private static void TrackSdkEvent(string eventName, Dictionary<string, object>? properties)
        {
            if (!_initialized) return;

            var state = _state;
            if (!state.Level.CanTrack()) return;

            var config = _config;
            if (config == null) return;

            EnqueueTrackedEvent(eventName, SnapshotCallerDict(properties), _session?.SessionId, state, config);
        }

        // See ReservedEvents. Unrecognised event names are never checked here.
        private static void ValidateReservedEventProperties(string eventName, Dictionary<string, object>? properties)
        {
            if (!ReservedEvents.RequiredProperties.TryGetValue(eventName, out var required)) return;

            var missing = new List<string>();
            foreach (var key in required)
            {
                if (properties == null || !(properties.ContainsKey(key) || HasLegacyKey(properties, key)))
                    missing.Add(key);
            }
            if (missing.Count > 0)
                throw new ArgumentException(AudienceLogs.TrackStringMissingRequiredProps(eventName, missing), nameof(properties));
        }

        private static bool HasLegacyKey(Dictionary<string, object> properties, string key) =>
            ReservedEvents.LegacyKeys.TryGetValue(key, out var legacy) && properties.ContainsKey(legacy);

        private static bool ResolveTestMode(AudienceConfig config) =>
            TestModeResolver?.Invoke(config.TestMode) ?? config.TestMode;

        // Shared tail for both Track overloads, TrackSdkEvent and TrackFromSession.
        private static void EnqueueTrackedEvent(
            string eventName,
            Dictionary<string, object>? properties,
            string? sessionId,
            ConsentState state,
            AudienceConfig config,
            DateTime? timestampOverride = null)
        {
            var anonymousId = Identity.GetOrCreate(config.PersistentDataPath!, state.Level);
            var deviceId = Identity.GetOrCreateDeviceId(config.PersistentDataPath!, state.Level);
            var userId = state.Level == ConsentLevel.Full ? state.UserId : null;
            var identityType = state.Level == ConsentLevel.Full ? state.IdentityType?.ToLowercaseString() : null;
            var msg = MessageBuilder.Track(eventName, anonymousId, userId, identityType, deviceId, Constants.LibraryVersion,
                state.Level.ToLowercaseString(), properties, sessionId, ResolveTestMode(config), timestampOverride);
            EnqueueTrack(msg);
        }

        // Bound to Session's TrackDelegate. sessionId is the value Session already
        // captured locally before any state reset, not read live from _session
        // (End() nulls the live session id before this fires for session_end).
        private static void TrackFromSession(string eventName, Dictionary<string, object> properties, string sessionId, DateTime? timestampOverride = null)
        {
            var state = _state;
            if (!_initialized || !state.Level.CanTrack()) return;
            var config = _config;
            if (config == null) return;
            EnqueueTrackedEvent(eventName, properties, sessionId, state, config, timestampOverride);
        }

        // -----------------------------------------------------------------
        // Identity
        // -----------------------------------------------------------------

        /// <summary>
        /// Attaches a known user ID to subsequent events. When <paramref name="identityType"/> is
        /// <see cref="IdentityType.Passport"/>, <paramref name="userId"/> must look like a real
        /// Passport ID (<c>connection|id</c> or a UUID); otherwise this throws.
        /// </summary>
        /// <param name="userId">The player's identifier within the chosen provider.</param>
        /// <param name="identityType">The identity provider that issued <paramref name="userId"/>.</param>
        /// <param name="traits">Optional player attributes (email, name, etc.).</param>
        public static void Identify(string userId, IdentityType identityType, Dictionary<string, object>? traits = null)
        {
            if (!_initialized) return;

            // Validate inputs before consent so a caller bug throws even when
            // consent is below Full (a no-op should never mask a bad argument).
            if (string.IsNullOrEmpty(userId))
                throw new ArgumentException(AudienceLogs.IdentifyEmptyUserId, nameof(userId));

            // Trim once: the validated id and the stored/sent id must match.
            userId = userId.Trim();

            if (identityType == IdentityType.Passport && !IsValidPassportId(userId))
                throw new ArgumentException(AudienceLogs.IdentifyPassportIdInvalidFormat(userId), nameof(userId));

            AudienceConfig? config;
            ConsentLevel level;
            // Update consent + userId under the init lock so they always move
            // together; another thread reading _state never sees one half-updated.
            lock (_initLock)
            {
                if (!_initialized) return;
                var current = _state;
                level = current.Level;
                if (!level.CanIdentify())
                {
                    Log.Warn(AudienceLogs.IdentifyDiscarded(level));
                    return;
                }
                config = _config;
                if (config == null) return;
                _state = current with { UserId = userId, IdentityType = identityType };
            }

            var anonymousId = Identity.GetOrCreate(config.PersistentDataPath!, level);
            var deviceId = Identity.GetOrCreateDeviceId(config.PersistentDataPath!, level);
            var msg = MessageBuilder.Identify(anonymousId, userId, deviceId, identityType.ToLowercaseString(),
                Constants.LibraryVersion, level.ToLowercaseString(), SnapshotCallerDict(traits), _session?.SessionId, ResolveTestMode(config));
            EnqueueIdentity(msg);
        }

        private static bool IsValidPassportId(string id)
        {
            var trimmed = id.Trim();
            return PassportIdPattern.IsMatch(trimmed) || PassportUuidPattern.IsMatch(trimmed);
        }

        /// <summary>
        /// Links two user IDs for the same player. <paramref name="fromId"/> and
        /// <paramref name="toId"/> must differ. When either side's identity
        /// type is <see cref="IdentityType.Passport"/>, that side's id must look
        /// like a real Passport ID (<c>connection|id</c> or a UUID); otherwise
        /// this throws.
        /// </summary>
        /// <param name="fromId">The previously-known identifier.</param>
        /// <param name="fromType">Identity provider for <paramref name="fromId"/>.</param>
        /// <param name="toId">The new identifier.</param>
        /// <param name="toType">Identity provider for <paramref name="toId"/>.</param>
        public static void Alias(string fromId, IdentityType fromType, string toId, IdentityType toType)
        {
            if (!_initialized) return;

            if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId))
                throw new ArgumentException(AudienceLogs.AliasEmptyIds);

            // Trim once: the validated ids and the sent ids must match.
            fromId = fromId.Trim();
            toId = toId.Trim();

            if (fromId == toId)
                throw new ArgumentException(AudienceLogs.AliasIdenticalIds);

            if (fromType == IdentityType.Passport && !IsValidPassportId(fromId))
                throw new ArgumentException(AudienceLogs.AliasPassportIdInvalidFormat("from", fromId), nameof(fromId));
            if (toType == IdentityType.Passport && !IsValidPassportId(toId))
                throw new ArgumentException(AudienceLogs.AliasPassportIdInvalidFormat("to", toId), nameof(toId));

            var state = _state;
            if (!state.Level.CanIdentify())
            {
                Log.Warn(AudienceLogs.AliasDiscarded(state.Level));
                return;
            }

            var config = _config;
            if (config == null) return;

            var anonymousId = Identity.GetOrCreate(config.PersistentDataPath!, state.Level);
            var deviceId = Identity.GetOrCreateDeviceId(config.PersistentDataPath!, state.Level);
            var msg = MessageBuilder.Alias(fromId, fromType.ToLowercaseString(), toId, toType.ToLowercaseString(),
                anonymousId, deviceId, Constants.LibraryVersion, state.Level.ToLowercaseString(), _session?.SessionId, ResolveTestMode(config));
            EnqueueIdentity(msg);
        }

        /// <summary>
        /// Logs out the current player. Call <see cref="FlushAsync"/> first
        /// to preserve queued events.
        /// </summary>
        public static void Reset()
        {
            // Phase 1 under _initLock: atomic _state.UserId clear + _session swap.
            // Blocking work (session drain, disk purge, identity wipe, new
            // session_start) runs outside the lock so callers racing on
            // _initLock don't wait.
            AudienceConfig? config;
            Session? oldSession;
            Session? newSession = null;
            EventQueue? queueForPurge;

            lock (_initLock)
            {
                if (!_initialized) return;
                config = _config;
                if (config == null) return;

                oldSession = _session;
                queueForPurge = _queue;
                _state = _state with { UserId = null, IdentityType = null };

                // Swap under the lock so racing SetConsent/OnPause/OnResume see
                // either the old, the new, or null; never a torn reference.
                _session = _state.Level.CanTrack() ? new Session(TrackFromSession) : null;
                newSession = _session;
            }

            // The logged-out player's game_launch is an unsent event too.
            DropHeldLaunch();

            // Phase 2 outside _initLock: Dispose enqueues session_end, PurgeAll wipes it,
            // RotateAnonymousId rotates anon_id (device_id kept), Start emits the new session_start.
            oldSession?.Dispose();
            queueForPurge?.PurgeAll();
            Identity.RotateAnonymousId(config.PersistentDataPath!);
            newSession?.Start();
        }

        private static void NotifyErrorCallback(Action<AudienceError>? onError, AudienceErrorCode code, string message)
        {
            if (onError == null) return;
            try
            {
                onError(new AudienceError(code, message));
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.OnErrorThrew(ex));
            }
        }

        // -----------------------------------------------------------------
        // Consent
        // -----------------------------------------------------------------

        /// <summary>
        /// Changes the player's consent level. Persists across restart.
        /// </summary>
        /// <remarks>
        /// Consent is recorded when an event is captured. Setting
        /// <see cref="ConsentLevel.None"/> ends the session and deletes the
        /// anonymous id and the device id, but events already queued keep the
        /// level they were captured with and are still sent (use
        /// <see cref="EraseAndStop"/> to drop them too). Dropping below
        /// <see cref="ConsentLevel.Full"/> also deletes the cached install referrer
        /// and any advertising id file an older version saved. A
        /// <c>game_launch</c> still waiting for the Android advertising id is sent
        /// without it, or dropped at <see cref="ConsentLevel.None"/>. A file that
        /// cannot be deleted
        /// (identity, advertising id or install referrer) is reported with
        /// <see cref="AudienceErrorCode.EraseFailed"/> and never reused or read.
        /// Raising consent during a run
        /// does not add advertising ids until the next launch, because they
        /// are read once, at <see cref="Init"/>, and only at Full.
        /// </remarks>
        /// <param name="level">The new consent level.</param>
        public static void SetConsent(ConsentLevel level) => SetConsentCore(level, null);

        // erasing: EraseAndStop is the caller. It gets the files this change could not delete in the list
        // it passes, and records and reports them itself. Otherwise this records and reports them.
        internal static void SetConsentCore(ConsentLevel level, EraseMarker? erasing)
        {
            if (!_initialized) return;

            var config = _config;
            if (config == null) return;

            // Snapshot check before any I/O: no-op if already at target consent.
            var snapshotPrevious = _state.Level;
            if (level == snapshotPrevious) return;

            // Raising consent: files an earlier erase could not delete go first, so the player is not
            // tracked under the ids they asked to have deleted.
            if (snapshotPrevious == ConsentLevel.None)
            {
                var store = _store;
                if (store != null)
                {
                    var left = RetryPendingErase(config.PersistentDataPath!, store, _queue, false, out var recordSaved);
                    if (left != null)
                        NotifyErrorCallback(config.OnError, AudienceErrorCode.EraseFailed, RetryFailedMessage(left, recordSaved));
                }
            }

            // Capture anonymousId for the PUT audit trail outside _initLock.
            // Identity methods hold their own _sync lock; disk I/O on a cold
            // cache (None → Anonymous/Full upgrade creates the UUID file) does
            // not block _initLock. A racing SetConsent may change _state
            // between this read and our lock acquire (acceptable, the racing
            // call fires its own PUT and our slightly-stale ID still
            // identifies the user.
            var anonymousIdForPut = snapshotPrevious == ConsentLevel.None
                ? Identity.GetOrCreate(config.PersistentDataPath!, level)
                : Identity.Get(config.PersistentDataPath!);

            // Phase 1 under _initLock: atomic _state swap and _session swap.
            // Phase 2 outside the lock runs the blocking side effects (persist,
            // dispose, backend sync, new session_start) so a concurrent
            // Shutdown / Init / Reset isn't held waiting on them.
            ConsentLevel previous;
            Session? oldSession = null;
            Session? newSession = null;

            lock (_initLock)
            {
                if (!_initialized) return;

                config = _config;
                if (config == null) return;

                var previousState = _state;
                previous = previousState.Level;
                if (level == previous) return;

                // Atomic swap: Level + UserId + IdentityType publish together.
                // Drop both on any downgrade out of Full so a racing
                // Track/Identify cannot observe (Anonymous, oldUserId).
                _state = new ConsentState(
                    level,
                    level == ConsentLevel.Full ? previousState.UserId : null,
                    level == ConsentLevel.Full ? previousState.IdentityType : null);

                if (level == ConsentLevel.None)
                {
                    // Swap the session reference under the lock; dispose outside.
                    // session_end is gated out by CanTrack (post-flip), matching
                    // revocation semantics.
                    oldSession = _session;
                    _session = null;
                    _scenes.Reset();
                }
                else if (previous == ConsentLevel.None && _session == null)
                {
                    // Upgrade from None: allocate + publish the new Session under
                    // the lock so a concurrent SetConsent / Init sees the new
                    // reference and the double-allocation guard above fires.
                    newSession = new Session(TrackFromSession);
                    _session = newSession;
                }
            }

            // Phase 2 outside _initLock.
            if (level == ConsentLevel.None) DropHeldLaunch();
            else if (level < ConsentLevel.Full) ReleaseHeldLaunch();

            PersistConsent(config, level);

            var notDeleted = erasing ?? new EraseMarker();
            if (level == ConsentLevel.None)
            {
                // Events already queued keep the consent level (and userId) they
                // were recorded with; a consent change only gates future
                // collection (GDPR: consent is determined at capture time). The
                // session is disposed and identity wiped so nothing new is
                // captured, but previously-recorded events are not purged.
                oldSession?.Dispose();
                if (!Identity.Reset(config.PersistentDataPath!)) notDeleted.Identity = true;
            }

            // Cached files only. Queued events are never touched.
            if (level < ConsentLevel.Full && level < previous)
                CachedAdIds.DeleteForLevel(config.PersistentDataPath!, level, notDeleted);

            if (erasing == null && !notDeleted.IsEmpty)
            {
                // Without a record the next opt-in would read a surviving identity file and bring the ids back.
                var recordSaved = EraseMarker.Add(config.PersistentDataPath!, notDeleted);
                NotifyErrorCallback(config.OnError, AudienceErrorCode.EraseFailed,
                    EraseFailedMessage($"SetConsent({level})", notDeleted, recordSaved));
            }

            newSession?.Start();
            if (level != ConsentLevel.None) SendPendingAutocapture();

            SyncConsentToBackend(level, anonymousIdForPut);
        }

        /// <summary>
        /// Stops tracking and forgets the player: consent becomes
        /// <see cref="ConsentLevel.None"/> (the backend is told, unless consent was
        /// already None), the anonymous id
        /// and device id are deleted and every unsent event is dropped. Use for an
        /// in-game "delete my data" control. Call <see cref="FlushAsync"/> first
        /// to keep queued events.
        /// </summary>
        /// <remarks>
        /// Does nothing before <see cref="Init"/>, and is safe to call again or
        /// when consent is already <see cref="ConsentLevel.None"/>. A batch
        /// already on its way to the network cannot be recalled. A file the OS
        /// refuses to delete (for example a locked file) stays on disk and
        /// <see cref="AudienceConfig.OnError"/> receives
        /// <see cref="AudienceErrorCode.EraseFailed"/>. That covers the identity file,
        /// queued event files and cached advertising ID files. The SDK remembers
        /// the files it could not delete: it never sends a queued event file,
        /// reuses the identity file or reads a cached advertising ID or install
        /// referrer file that is on that list, and it tries to delete
        /// them again at every <see cref="Init"/> and before
        /// <see cref="SetConsent"/> raises consent above <see cref="ConsentLevel.None"/>.
        /// A file that stays locked for good stays on disk but is never read or sent.
        /// Events captured after the erase are sent as usual. To log
        /// a player out and keep tracking, use <see cref="Reset"/>.
        /// </remarks>
        public static void EraseAndStop()
        {
            EventQueue? queue;
            AudienceConfig? config;
            lock (_initLock)
            {
                if (!_initialized) return;
                queue = _queue;
                config = _config;
            }
            if (config == null) return;

            DropHeldLaunch();

            var path = config.PersistentDataPath!;
            BeginErase(path);

            // Purges before the flip to drop what is already queued before SetConsent does its
            // I/O, and after it for events tracked in between. Queue and config are held
            // here because an OnError callback inside SetConsent may call Shutdown.
            var leftByFirstPurge = new EraseMarker();
            queue?.PurgeAll(leftByFirstPurge);
            SetConsentCore(ConsentLevel.None, leftByFirstPurge);
            if (_state.Level != ConsentLevel.None)
            {
                // another thread raised consent again
                EraseMarker.SaveKeepingSynced(path, leftByFirstPurge);
                return;
            }

            // Only these last results count: a delete that failed earlier and now succeeded is not a failure.
            var left = new EraseMarker();
            queue?.PurgeAll(left);
            _pendingAutocapture.Clear();

            // SetConsent returns early when consent is already None, so the wipe cannot be left to it.
            if (!Identity.Reset(path)) left.Identity = true;
            CachedAdIds.DeleteForLevel(path, ConsentLevel.None, left);

            // Consent that was never saved (Init at None, no SetConsent yet) is not
            // persisted by SetConsent, so an explicit erase has to save it.
            if (ConsentStore.Load(path) != ConsentLevel.None)
                PersistConsent(config, ConsentLevel.None);

            var recordSaved = EraseMarker.SaveKeepingSynced(path, left);
            if (!left.IsEmpty || !recordSaved)
                NotifyErrorCallback(config.OnError, AudienceErrorCode.EraseFailed,
                    EraseFailedMessage("EraseAndStop", left, recordSaved));
        }

        // The marker goes down before the erase deletes anything: a crash in the middle still leaves one, and
        // no send reads a file while the erase runs. It shrinks to the files that survive.
        internal static bool BeginErase(string persistentDataPath) =>
            EraseMarker.SaveKeepingSynced(persistentDataPath, new EraseMarker { Unknown = true });

        // Deletes again what an earlier erase left behind, then saves what is still there (no marker when
        // nothing is). At a saved None, alsoIdentity deletes the identity file even without a marker.
        // Null when everything is gone; otherwise what is left. recordSaved is false when that list could
        // not be saved. queue is null at Init, before one exists.
        private static EraseMarker? RetryPendingErase(
            string persistentDataPath, DiskStore store, EventQueue? queue, bool alsoIdentity, out bool recordSaved)
        {
            recordSaved = true;
            var pending = EraseMarker.Load(persistentDataPath);
            if (pending == null && !alsoIdentity) return null;

            pending ??= new EraseMarker();
            if (alsoIdentity) pending.Identity = true;

            var left = new EraseMarker();
            if (pending.Unknown)
            {
                // The list cannot be trusted, so erase everything, the way EraseAndStop does.
                if (!Identity.Reset(persistentDataPath)) left.Identity = true;
                if (queue != null) queue.PurgeAll(left);
                else store.DeleteAll(left);
                CachedAdIds.DeleteForLevel(persistentDataPath, ConsentLevel.None, left);
            }
            else
            {
                if (pending.Identity && !Identity.Reset(persistentDataPath)) left.Identity = true;
                store.DeleteNamed(pending.QueueFiles, left);
                store.DeleteSent(pending.SentFiles, left);
                CachedAdIds.DeleteNamed(persistentDataPath, pending.AdIdFiles, left);
            }

            // Consent calls the backend was done with. unknown does not reach them: a pending opt-out must be sent.
            ConsentSyncQueue.DeleteSynced(persistentDataPath, pending.SyncedFiles, left);

            // A sender thread can list a file between the read above and here, so only what this retry handled goes.
            RetryDeletedForTesting?.Invoke();
            recordSaved = EraseMarker.Resolve(persistentDataPath, pending, left);
            // Delivered files that stay are listed again and only logged: no erase was asked for.
            var report = left.HasEraseEntries || (!recordSaved && pending.HasEraseEntries);
            return report ? left : null;
        }

        private static string EraseFailedMessage(string who, EraseMarker left, bool recordSaved)
        {
            var files = left.Describe();
            var message = files.Length > 0
                ? $"{who} could not delete {files}."
                : $"{who} could not clear its record of the erase.";
            if (!recordSaved && files.Length > 0)
                message += " That list could not be saved, so a later launch cannot try again.";
            return message;
        }

        private static string RetryFailedMessage(EraseMarker left, bool recordSaved)
        {
            var message = EraseFailedMessage("The retry of an earlier erase", left, recordSaved);
            return recordSaved
                ? message + " They are tried again at the next launch and before consent is raised."
                : message;
        }

        private static void PersistConsent(AudienceConfig config, ConsentLevel level)
        {
            // PersistentDataPath validated non-null in Init; compiler can't propagate that.
            var path = config.PersistentDataPath!;
            try
            {
                ConsentStore.Save(path, level);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // A level that cannot be saved must not leave an older, more permissive one for the next
                // launch. A .tmp at or below this level stays and wins. The stale .tmp goes first because it
                // would beat the overwrite; Clear is the last resort and leaves config.Consent to apply.
                if (LoadsMorePermissiveThan(path, level)) ConsentStore.RemoveUnfinishedWrite(path);
                if (LoadsMorePermissiveThan(path, level)) ConsentStore.TryOverwrite(path, level);
                if (LoadsMorePermissiveThan(path, level)) ConsentStore.Clear(path);

                Log.Warn(AudienceLogs.ConsentPersistFailed(ex));
                NotifyErrorCallback(config.OnError, AudienceErrorCode.ConsentPersistFailed,
                    $"Consent persist failed: {ex.Message}");
            }
        }

        private static bool LoadsMorePermissiveThan(string persistentDataPath, ConsentLevel level) =>
            ConsentStore.Load(persistentDataPath) > level;

        // PUT /v1/audience/tracking-consent. The call is saved to disk first and kept until
        // the backend answers 2xx, so it survives being offline or the game closing.
        private static void SyncConsentToBackend(ConsentLevel level, string? anonymousId)
        {
            var body = Json.Serialize(new Dictionary<string, object>
            {
                ["status"] = level.ToLowercaseString(),
                ["source"] = Constants.ConsentSource,
                // Explicit null lets the backend distinguish "unknown" from a missing field.
                ["anonymousId"] = anonymousId!,
            });

            // Not cleared by Shutdown: a SetConsent that lost the race with it still has to leave
            // its call on disk, and a stopped queue does that without sending.
            _consentSync?.Add(body);
        }

        // -----------------------------------------------------------------
        // Mobile attribution
        // -----------------------------------------------------------------

        /// <summary>
        /// Requests the iOS App Tracking Transparency authorization. Triggers
        /// the system prompt on first call; returns the cached status on
        /// subsequent calls.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Studios decide when to show the prompt. Apple's HIG requires it
        /// to fire at a moment that makes the value to the player obvious,
        /// not at SDK Init. The SDK shows it at any consent level and whatever
        /// <see cref="AudienceConfig.EnableMobileAttribution"/> is, because the
        /// permission covers the whole app. After the player allows tracking,
        /// the IDFA is sent in the <c>game_launch</c> event on the next
        /// <see cref="ImmutableAudience.Init"/>, but only at
        /// <see cref="ConsentLevel.Full"/> with
        /// <see cref="AudienceConfig.EnableMobileAttribution"/> and the
        /// <c>AUDIENCE_MOBILE_ATTRIBUTION</c> define on. In any other state, or
        /// before Init, the SDK logs a warning and still shows the prompt.
        /// </para>
        /// <para>
        /// Resolves to <see cref="TrackingAuthorizationStatus.NotDetermined"/>
        /// in three distinct cases. Callers who use this signal to decide
        /// whether to retry should consult the SDK log to disambiguate:
        /// </para>
        /// <list type="bullet">
        ///   <item>The user has not yet been prompted, or the prompt was dismissed without a choice.</item>
        ///   <item>The platform is not iOS, the iOS version is &lt; 14, or the build does not have the <c>AUDIENCE_MOBILE_ATTRIBUTION</c> define.</item>
        ///   <item>The native call threw an unexpected exception (logged via <c>Log.Warn</c>).</item>
        /// </list>
        /// </remarks>
        /// <returns>
        /// A task that completes with the user's authorization decision.
        /// </returns>
        public static async Task<TrackingAuthorizationStatus> RequestTrackingAuthorizationAsync()
        {
            var provider = TrackingAuthorizationRequestProvider;
            if (provider == null)
                return TrackingAuthorizationStatus.NotDetermined;

            WarnIfIdfaWillNotBeUsed();

            int status;
            try
            {
                status = await provider().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.TrackingAuthorizationRequestThrew(ex));
                return TrackingAuthorizationStatus.NotDetermined;
            }

            // Defensively clamp: any value outside Apple's documented range
            // (0..3) is surfaced as NotDetermined rather than as an invalid
            // enum cast that callers can't pattern-match safely.
            if (status < 0 || status > 3)
                return TrackingAuthorizationStatus.NotDetermined;

            // Pass the resolved status directly to avoid a redundant native call.
            var config = _config;
            if (_initialized && config != null)
                CheckAndFireAttStatusChanged(config, _state.Level, status);

            return (TrackingAuthorizationStatus)status;
        }

        // The prompt is app-wide and studios own it, so it is never blocked here.
        private static void WarnIfIdfaWillNotBeUsed()
        {
            var config = _config;
            if (!_initialized || config == null)
            {
                Log.Warn(AudienceLogs.TrackingAuthorizationBeforeInit);
                return;
            }

            var level = _state.Level;
            if (!config.EnableMobileAttribution || !level.CanIdentify())
                Log.Warn(AudienceLogs.TrackingAuthorizationNotUsed(config.EnableMobileAttribution, level));
        }

        // -----------------------------------------------------------------
        // Flush / Shutdown
        // -----------------------------------------------------------------

        /// <summary>
        /// Sends all pending events now.
        /// </summary>
        /// <remarks>
        /// An event file that was sent but cannot be deleted (for example a locked file)
        /// is remembered and never sent again, so the flush still finishes. It is
        /// deleted again at the next <see cref="Init"/>.
        /// </remarks>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes when the flush finishes.</returns>
        public static async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            if (!_initialized) return;

            var queue = _queue;
            var transport = _transport;
            if (queue == null || transport == null) return;

            ReleaseHeldLaunch();
            queue.FlushSync();

            // Only one send runs at a time. Without this, two FlushAsync
            // callers would both read the same batch from disk and send it
            // twice. Yield while another caller (the timer or another
            // FlushAsync) holds the in-flight slot.
            while (Interlocked.CompareExchange(ref _sendInFlight, 1, 0) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            try
            {
                // Checked here too: a batch that fails before it is sent never reaches the HTTP call that reports it.
                cancellationToken.ThrowIfCancellationRequested();
                while (!transport.IsInBackoffWindow &&
                       await transport.SendBatchAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (ObjectDisposedException)
            {
                // Concurrent Shutdown disposed the transport. Exit silently;
                // caller is tearing down.
            }
            finally
            {
                Interlocked.Exchange(ref _sendInFlight, 0);
            }
        }

        /// <summary>
        /// Flushes and stops the SDK.
        /// </summary>
        public static void Shutdown()
        {
            // Before session_end, so the launch is not lost when the game quits mid-read.
            ReleaseHeldLaunch();

            // Fire session_end before taking _initLock. _initialized is still
            // true here so Track's CanTrack gate lets it through. Idempotent
            // under concurrent Shutdown / SetConsent(None) via the _sessionId
            // reset inside EmitEndAndSeal: a second call finds _sessionId
            // null and no-ops. Heartbeat timer drain still runs in Phase 2
            // via session.Dispose(); its re-emission inside End() also no-ops.
            _session?.EmitEndAndSeal();

            // Phase 1 under _initLock: flip _initialized and capture references.
            // Other callers racing on _initLock re-check _initialized once they
            // acquire and early-return, so they don't wait on Phase 2's drain /
            // flush / dispose budget (up to ~10s worst case).
            Session? session;
            Timer? timer;
            EventQueue? queue;
            HttpTransport? transport;
            HttpClient? controlClient;
            CancellationTokenSource? cts;
            ConsentSyncQueue? consentSync;
            int timeoutMs;

            lock (_initLock)
            {
                if (!_initialized) return;

                // Race guard: a concurrent Reset or SetConsent(upgrade-from-None)
                // may have swapped _session to a new instance that has already
                // fired session_start. Seal it too so its session_end lands
                // before the flag flip. Idempotent on the same instance (no-op
                // via _sessionId null check); the slow path only runs when
                // Reset fully completed its Start() between the outside-lock
                // call above and this point (a narrow window).
                _session?.EmitEndAndSeal();

                // Flip the gate. Init / SetConsent / Reset acquiring after
                // this see _initialized == false and return cleanly.
                _initialized = false;

                session = _session;
                _session = null;
                timer = _sendTimer;
                _sendTimer = null;
                queue = _queue;
                _queue = null;
                transport = _transport;
                _transport = null;
                controlClient = _controlClient;
                _controlClient = null;
                cts = _shutdownCancellationSource;
                _shutdownCancellationSource = null;
                consentSync = _consentSync;

                timeoutMs = _config?.ShutdownFlushTimeoutMs ?? 2_000;

                // Drop Identity's in-memory cache so a later Init with a different
                // persistentDataPath reads the new file, not the stale cached id.
                Identity.ClearCache();

                _config = null;
                _autocapture = null;
                _pendingAutocapture.Clear();
                _scenes.ForgetAdditive();
                _store = null;
                _state = _state with { UserId = null, IdentityType = null };
            }

            // Phase 2 outside _initLock: end session, drain timers, flush, dispose.

            StopButtonCapture();

            // End session first so session_end hits the queue before the final flush.
            session?.Dispose();

            // Parameterless Timer.Dispose would return immediately and race SendBatch.
            TimerDisposal.DisposeAndWait(timer, TimeSpan.FromSeconds(2));

            // Clear the gate in case WaitOne timed out with SendBatch still running
            // (a later Init would otherwise be stranded at 1).
            Interlocked.Exchange(ref _sendInFlight, 0);

            queue?.Shutdown();

            // Best-effort final send, capped so a slow network can't hang quit.
            if (transport != null)
            {
                try
                {
                    var send = transport.SendBatchAsync();
                    if (!send.Wait(timeoutMs))
                    {
                        Log.Warn(AudienceLogs.ShutdownFlushExceeded(timeoutMs));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(AudienceLogs.ShutdownFlushThrew(ex));
                }
            }

            // Cancel in-flight control-plane requests before disposing the client
            // so awaiters see OperationCanceledException, not ObjectDisposedException.
            cts?.Cancel();

            // The cancelled call stays on disk. Waiting keeps the client alive until the
            // request has seen the cancellation.
            consentSync?.WaitForIdle(TimeSpan.FromSeconds(1));

            transport?.Dispose();
            queue?.Dispose();
            controlClient?.Dispose();
            cts?.Dispose();
        }

        // -----------------------------------------------------------------
        // Internal: shared with tests and AudienceUnityHooks
        // -----------------------------------------------------------------

        // Providers reassigned by SubsystemRegistration.
        internal static void ResetState()
        {
            // Shutdown manages its own serialisation and releases _initLock before
            // its Phase 2 teardown, so calling it here does not strand waiters.
            Shutdown();
            DropHeldLaunch();

            lock (_initLock)
            {
                _state = ConsentState.None;
                RetryDeletedForTesting = null;
                // Defensive: Shutdown nulls _session too, but a future refactor
                // that bails before that null must not leak a stale Session.
                _session = null;
                _scenes = new SceneTracker();
                Identity.ClearCache();
            }
        }

        internal static void FlushQueueToDiskForTesting() => _queue?.FlushSync();

        // Drives SendBatch without a real timer so the overlapping-tick guard is testable.
        internal static void SendBatchForTesting() => SendBatch();

        // Drives a single heartbeat so lifecycle tests don't wait the 60s cadence.
        internal static void InvokeSessionHeartbeatForTesting() => _session?.OnHeartbeat();

        // -----------------------------------------------------------------
        // Private
        // -----------------------------------------------------------------

        // Shallow-copy the caller's dict so a post-call mutation cannot race the drain-thread serialiser.
        private static Dictionary<string, object>? SnapshotCallerDict(Dictionary<string, object>? src) =>
            src != null ? new Dictionary<string, object>(src) : null;

        // Finalises consent at the moment the event is recorded (enqueued),
        // inside the drain lock. If consent has since dropped to None the
        // message is discarded; if it dropped to Anonymous the userId is
        // stripped. This gates the in-flight event only -- events already in
        // the queue are never rewritten by a later consent change.
        private static void EnqueueTrack(Dictionary<string, object>? msg)
        {
            MergeUnityContext(msg);
            _queue?.EnqueueChecked(msg, m =>
            {
                var state = _state;
                if (!state.Level.CanTrack()) return null;
                m[MessageFields.ConsentLevel] = state.Level.ToLowercaseString();
                if (state.Level != ConsentLevel.Full)
                {
                    m.Remove(MessageFields.UserId);
                    m.Remove(MessageFields.IdentityType);
                    StripAdIds(m);
                }
                return m;
            });
        }

        // The ad ids ride only on the SDK's own launch and ATT events. Read at Full, they
        // can reach here after consent has dropped; the level stamped just above decides.
        // A game's own properties are left alone.
        private static void StripAdIds(Dictionary<string, object> m)
        {
            if (!(m.TryGetValue("eventName", out var name) && name is string eventName)) return;
            if (eventName != BuiltInEvents.GameLaunch && eventName != BuiltInEvents.TrackingAuthorizationChanged) return;
            if (!(m.TryGetValue("properties", out var value) && value is Dictionary<string, object> properties)) return;

            properties.Remove("idfa");
            properties.Remove("gaid");
            // From the same Android read as gaid, so Full only too.
            properties.Remove("gaid_limit_ad_tracking");
        }

        // Sends the held game_launch now, without the advertising id.
        private static void ReleaseHeldLaunch() =>
            Interlocked.Exchange(ref _heldLaunch, null)?.ReleaseWithoutAdId();

        private static void DropHeldLaunch() =>
            Interlocked.Exchange(ref _heldLaunch, null)?.Drop();

        private static bool IsAdIdKey(string key) => key == "idfa" || key == "gaid";

        // Identify / Alias require Full; drop if consent has downgraded.
        private static void EnqueueIdentity(Dictionary<string, object>? msg)
        {
            MergeUnityContext(msg);
            _queue?.EnqueueChecked(msg, m =>
                _state.Level == ConsentLevel.Full ? m : null);
        }

        private static void MergeUnityContext(Dictionary<string, object>? msg)
        {
            if (msg == null) return;

            var provider = ContextProvider;
            if (provider == null) return;

            IReadOnlyDictionary<string, object>? extra;
            try
            {
                extra = provider();
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.ContextProviderThrew(ex));
                return;
            }
            if (extra == null) return;

            if (!(msg.TryGetValue("context", out var ctxObj) && ctxObj is Dictionary<string, object> ctx))
            {
                ctx = new Dictionary<string, object>();
                msg["context"] = ctx;
            }

            foreach (var kv in extra)
                ctx[kv.Key] = kv.Value;
        }

        private static void SendBatch()
        {
            // If a previous send is still running, skip this one. That send
            // will reschedule the next tick when it finishes.
            if (Interlocked.CompareExchange(ref _sendInFlight, 1, 0) != 0)
                return;

            try
            {
                var transport = _transport;
                if (transport == null) return;

                if (!transport.IsInBackoffWindow)
                {
                    try
                    {
                        transport.SendBatchAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        // Timer-thread callback; no caller above to catch.
                        Log.Warn(AudienceLogs.SendBatchUnexpected(ex));
                    }
                }

                RescheduleSendTimer(transport);
            }
            finally
            {
                Interlocked.Exchange(ref _sendInFlight, 0);
            }
        }

        // Realigns the timer to NextAttemptAt so backoff windows aren't repolled.
        private static void RescheduleSendTimer(HttpTransport transport)
        {
            var timer = _sendTimer;
            var config = _config;
            if (timer == null || config == null || transport == null) return;

            var sendIntervalMs = Math.Max(1, config.FlushIntervalSeconds) * 1000;
            var nextMs = sendIntervalMs;

            if (transport.NextAttemptAt is DateTime scheduled)
            {
                var delayMs = (scheduled - DateTime.UtcNow).TotalMilliseconds;
                if (delayMs > sendIntervalMs)
                    nextMs = (int)Math.Min(int.MaxValue, delayMs);
            }

            timer.Change(nextMs, sendIntervalMs);
        }

        // Resolves Steamworks.SteamAPI (Steamworks.NET) across all common install methods:
        //   UPM / OpenUPM package  → com.rlabrecque.steamworks.net
        //   .dll plugin in Assets  → Steamworks.NET
        //   source files in Assets → Assembly-CSharp
        // Returns null when Steamworks.NET is not present.
        private static System.Type? ResolveSteamApiType() =>
            System.Type.GetType("Steamworks.SteamAPI, com.rlabrecque.steamworks.net")
            ?? System.Type.GetType("Steamworks.SteamAPI, Steamworks.NET")
            ?? System.Type.GetType("Steamworks.SteamAPI, Assembly-CSharp");

        // Resolves Steamworks.SteamClient (Facepunch.Steamworks) across common install methods.
        // Facepunch ships platform-specific DLLs; the assembly name encodes the platform:
        //   macOS/Linux → Facepunch.Steamworks.Posix
        //   Windows 64  → Facepunch.Steamworks.Win64
        //   Windows 32  → Facepunch.Steamworks.Win32
        //   Source in Assets → Assembly-CSharp
        // Returns null when Facepunch.Steamworks is not present.
        private static System.Type? ResolveFacepunchSteamClientType() =>
            System.Type.GetType("Steamworks.SteamClient, Facepunch.Steamworks.Posix")
            ?? System.Type.GetType("Steamworks.SteamClient, Facepunch.Steamworks.Win64")
            ?? System.Type.GetType("Steamworks.SteamClient, Facepunch.Steamworks.Win32")
            ?? System.Type.GetType("Steamworks.SteamClient, Assembly-CSharp");

        // Sets distribution_platform = "steam" when any supported Steam wrapper is
        // detected as active. Config override wins afterward (line ~1195).
        private static void TryDetectSteamPlatform(Dictionary<string, object> properties)
        {
            try
            {
                if (IsSteamworksNetRunning() || IsFacepunchSteamValid())
                    properties["distribution_platform"] = DistributionPlatforms.Steam;
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.SteamPlatformDetectionFailed(ex));
            }
        }

        // Calls Identify with the logged-in SteamID64. Tries Steamworks.NET first,
        // then Facepunch.Steamworks. No-ops if neither is present, Steam is not
        // running, the ID is invalid, or consent is below Full.
        private static void TryIdentifySteamUser()
        {
            try
            {
                if (!TryGetSteamworksNetId(out var id) && !TryGetFacepunchId(out id))
                    return;
                Log.Debug(AudienceLogs.SteamAutoIdentified(id!));
                Identify(id!, IdentityType.Steam);
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.SteamIdentityCollectionFailed(ex));
            }
        }

        // Returns true if Steamworks.NET's SteamAPI.IsSteamRunning() is true.
        private static bool IsSteamworksNetRunning()
        {
            var steamApi = ResolveSteamApiType();
            if (steamApi == null) return false;
            return steamApi.GetMethod("IsSteamRunning")?.Invoke(null, null) as bool? == true;
        }

        // Returns true if Facepunch.Steamworks's SteamClient.IsValid is true.
        private static bool IsFacepunchSteamValid()
        {
            var steamClient = ResolveFacepunchSteamClientType();
            if (steamClient == null) return false;
            return steamClient.GetProperty("IsValid")?.GetValue(null) as bool? == true;
        }

        // Reads the SteamID64 via Steamworks.NET (SteamUser.GetSteamID → m_SteamID ulong).
        // Attempts SteamAPI.Init() first so the sample app works without manual Steam init;
        // in shipping games Init() is already called before our SDK runs.
        private static bool TryGetSteamworksNetId(out string? id)
        {
            id = null;
            var steamApi = ResolveSteamApiType();
            if (steamApi == null) return false;
            if (steamApi.GetMethod("IsSteamRunning")?.Invoke(null, null) as bool? != true) return false;

            // Safe to call even if already initialised; returns false but is otherwise a no-op.
            steamApi.GetMethod("Init")?.Invoke(null, null);

            var steamUserType =
                System.Type.GetType("Steamworks.SteamUser, com.rlabrecque.steamworks.net")
                ?? System.Type.GetType("Steamworks.SteamUser, Steamworks.NET")
                ?? System.Type.GetType("Steamworks.SteamUser, Assembly-CSharp");
            if (steamUserType == null) return false;

            var steamId = steamUserType.GetMethod("GetSteamID")?.Invoke(null, null);
            if (steamId == null) return false;

            // CSteamID.m_SteamID == 0 means not logged in / not initialised.
            var raw = steamId.GetType().GetField("m_SteamID")?.GetValue(steamId);
            if (raw == null || (ulong)raw == 0) return false;

            id = ((ulong)raw).ToString();
            return true;
        }

        // Reads the SteamID64 via Facepunch.Steamworks (SteamClient.SteamId.Value ulong).
        // Requires SteamClient.Init(appId) to have been called by the game already;
        // the SDK cannot call it as the appId is unknown.
        private static bool TryGetFacepunchId(out string? id)
        {
            id = null;
            var steamClient = ResolveFacepunchSteamClientType();
            if (steamClient == null) return false;
            if (steamClient.GetProperty("IsValid")?.GetValue(null) as bool? != true) return false;

            var steamIdProp = steamClient.GetProperty("SteamId");
            var steamId = steamIdProp?.GetValue(null);
            if (steamId == null) return false;

            // Facepunch SteamId exposes Value as a public ulong field (not a property).
            var raw = steamId.GetType().GetField("Value")?.GetValue(steamId);
            if (raw == null || (ulong)raw == 0) return false;

            id = ((ulong)raw).ToString();
            return true;
        }

        // Resolves PlayEveryWare.EpicOnlineServices.EOSManager across install methods.
        // Returns null when the EOS Unity plugin is not present.
        private static System.Type? ResolveEosManagerType() =>
            System.Type.GetType("PlayEveryWare.EpicOnlineServices.EOSManager, PlayEveryWare.EpicOnlineServices")
            ?? System.Type.GetType("PlayEveryWare.EpicOnlineServices.EOSManager, com.playeveryware.eos.core")
            ?? System.Type.GetType("PlayEveryWare.EpicOnlineServices.EOSManager, Assembly-CSharp");

        // Gets the initialised PlatformInterface handle from EOSManager.Instance.
        // Returns null when the EOS plugin is absent or EOS has not been initialised.
        private static object? GetEosPlatformInterface()
        {
            var managerType = ResolveEosManagerType();
            if (managerType == null) return null;
            // Use the compiled getter name (get_Instance) for IL2CPP compatibility;
            // property metadata can be stripped even when the method body survives.
            var instance = managerType.GetMethod("get_Instance")?.Invoke(null, null)
                ?? managerType.GetProperty("Instance")?.GetValue(null);
            if (instance == null) return null;
            return instance.GetType().GetMethod("GetEOSPlatformInterface")?.Invoke(instance, null);
        }

        // Sets distribution_platform = "epic" when the game was launched from the Epic
        // Games Store launcher. Uses command-line args injected by the EGS launcher
        // (-epicenv=, -epicapp=) rather than EOS-being-initialised, which would
        // misattribute Steam games that use EOS purely for cross-play.
        // Config override wins afterward.
        private static void TryDetectEpicPlatform(Dictionary<string, object> properties)
        {
            try
            {
                if (IsLaunchedFromEpicGamesStore())
                    properties["distribution_platform"] = DistributionPlatforms.Epic;
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.EpicPlatformDetectionFailed(ex));
            }
        }

        // EGS launcher injects these args into every game it launches, regardless of
        // whether the game integrates EOS. Absent when EOS is used for cross-play only.
        // -EpicPortal is the strongest signal (bare flag, no value); -epicapp= and
        // -epicenv= are the environment/artifact identifiers also always present.
        private static bool IsLaunchedFromEpicGamesStore()
        {
            var args = Environment.GetCommandLineArgs();
            foreach (var arg in args)
            {
                if (arg.Equals("-EpicPortal", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("-epicenv=", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("-epicapp=", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // Calls Identify with the logged-in EOS ProductUserId.
        // No-op if EOS is not present, not initialised, no user is logged in,
        // or consent is below Full.
        private static void TryIdentifyEpicUser()
        {
            try
            {
                if (!TryGetEpicAccountId(out var id))
                    return;
                Log.Debug(AudienceLogs.EpicAutoIdentified(id!));
                Identify(id!, IdentityType.Epic);
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.EpicIdentityCollectionFailed(ex));
            }
        }

        // Reads the EOS EpicAccountId via AuthInterface.GetLoggedInAccountByIndex(0).
        // EpicAccountId is the player's Epic Games Account, consistent across all products.
        // Requires the game to have already initialised EOS via EOSManager.
        private static bool TryGetEpicAccountId(out string? id)
        {
            id = null;

            // Guard: EOS C# bindings must be present (assembly name varies by install method).
            if (System.Type.GetType("Epic.OnlineServices.Auth.AuthInterface, com.Epic.OnlineServices") == null
                && System.Type.GetType("Epic.OnlineServices.Auth.AuthInterface, EOSSDK") == null)
                return false;

            var platformInterface = GetEosPlatformInterface();
            if (platformInterface == null) return false;

            var authInterface = platformInterface.GetType()
                .GetMethod("GetAuthInterface")?.Invoke(platformInterface, null);
            if (authInterface == null) return false;

            // Skip if no accounts are logged in.
            var countResult = authInterface.GetType()
                .GetMethod("GetLoggedInAccountsCount")?.Invoke(authInterface, null);
            if (!(countResult is int count && count > 0)) return false;

            // C# binding takes a plain int index, not an options struct.
            var epicAccountId = authInterface.GetType()
                .GetMethod("GetLoggedInAccountByIndex")?.Invoke(authInterface, new object[] { 0 });
            if (epicAccountId == null) return false;

            if (epicAccountId.GetType().GetMethod("IsValid")?.Invoke(epicAccountId, null) as bool? != true)
                return false;

            id = epicAccountId.ToString();
            return !string.IsNullOrEmpty(id);
        }

        // consentAtInit only gates the launch; Track still checks live _state via CanTrack.
        private static void FireGameLaunch(
            AudienceConfig config,
            ConsentLevel consentAtInit,
            bool? skanRegistered = null,
            IReadOnlyDictionary<string, object>? attributionContext = null,
            Action<Action<AdIdReading?>>? adIdReader = null)
        {
            if (!consentAtInit.CanTrack()) return;

            var properties = new Dictionary<string, object>();

            // Unity auto-detected context (platform, version, buildGuid, unityVersion).
            // Core stays pure C#; Unity layer fills via LaunchContextProvider.
            var provider = LaunchContextProvider;
            if (provider != null)
            {
                IReadOnlyDictionary<string, object>? unityContext = null;
                try { unityContext = provider(); }
                catch (Exception ex)
                {
                    Log.Warn(AudienceLogs.LaunchContextProviderThrew(ex));
                }

                if (unityContext != null)
                {
                    foreach (var kvp in unityContext)
                        properties[kvp.Key] = kvp.Value;
                }
            }

            // Auto-detect distribution platform via reflection. Config override wins below.
            TryDetectSteamPlatform(properties);
            TryDetectEpicPlatform(properties);

            // Config-supplied distributionPlatform overrides the auto-detected value.
            if (config.DistributionPlatform != null)
                properties["distribution_platform"] = config.DistributionPlatform;

            // Emitted only on the first launch where SKAN registration fires.
            if (skanRegistered == true)
                properties["skan_registered"] = true;

            // iOS ATT/IDFA snapshot, merged after Unity context so attribution
            // keys are authoritative if both sources happen to set the same key.
            // idfa and gaid are cross-app device identifiers, same privacy class as
            // userId, so Full only. The Unity providers read neither below Full;
            // this is the second gate. att_status is non-identifying and ships at
            // Anon+Full.
            if (attributionContext != null)
            {
                var canIdentify = consentAtInit.CanIdentify();
                foreach (var kvp in attributionContext)
                {
                    if (!canIdentify && IsAdIdKey(kvp.Key))
                        continue;
                    properties[kvp.Key] = kvp.Value;
                }
            }

            if (adIdReader != null && consentAtInit.CanIdentify())
            {
                HoldGameLaunch(properties, adIdReader);
                return;
            }

            TrackSdkEvent(BuiltInEvents.GameLaunch, properties.Count > 0 ? properties : null);
        }

        // The event keeps the time and session it had at launch, whenever it is sent.
        private static void HoldGameLaunch(Dictionary<string, object> properties, Action<Action<AdIdReading?>> adIdReader)
        {
            if (!_initialized) return;

            var timestamp = DateTime.UtcNow;
            var sessionId = _session?.SessionId;
            var held = new HeldGameLaunch(
                properties, sent => SendHeldGameLaunch(sent, sessionId, timestamp), GameLaunchAdIdWaitMs);
            Interlocked.Exchange(ref _heldLaunch, held)?.ReleaseWithoutAdId();
            held.Start(adIdReader);
        }

        private static void SendHeldGameLaunch(Dictionary<string, object> properties, string? sessionId, DateTime timestamp)
        {
            if (!_initialized) return;

            var state = _state;
            if (!state.Level.CanTrack()) return;

            var config = _config;
            if (config == null) return;

            // The read can finish just after consent drops. Both keys come from that one read.
            if (state.Level != ConsentLevel.Full)
            {
                properties.Remove("gaid");
                properties.Remove("gaid_limit_ad_tracking");
            }

            EnqueueTrackedEvent(BuiltInEvents.GameLaunch, properties, sessionId, state, config, timestamp);
        }

        // Marks the first launch of an install and the first launch on a new
        // game version. The version is saved at every consent level and with
        // the group switched off, so a later change never sends a stale event.
        // A player who starts at None and consents later, as a consent popup does,
        // would otherwise never send first_launch: the launch is recorded at Init
        // at any consent level. Hold the event until consent allows it.
        private static void TrackAutocaptureOrHold(AutocaptureGroup group, string eventName, Dictionary<string, object>? properties)
        {
            if (_pendingAutocapture.TryHold(() => _state.Level, group, eventName, properties)) return;
            TrackAutocapture(group, eventName, properties);
        }

        private static void SendPendingAutocapture()
        {
            // An item still below its minimum is held again.
            foreach (var item in _pendingAutocapture.TakeAll())
                TrackAutocaptureOrHold(item.Group, item.EventName, item.Properties);
        }

        private static void FireAppVersionEvents(AudienceConfig config, bool hadPriorState)
        {
            var version = ReadLaunchVersion();
            var (kind, previousVersion) = AppVersionTracker.Observe(config.PersistentDataPath!, version, hadPriorState);

            if (kind == AppLaunchKind.FirstLaunch)
                TrackAutocaptureOrHold(AutocaptureGroup.FirstLaunch, AutocaptureGroups.FirstLaunch, null);
            else if (kind == AppLaunchKind.Updated)
                TrackAutocaptureOrHold(AutocaptureGroup.AppUpdated, AutocaptureGroups.AppUpdated, new Dictionary<string, object>
                {
                    ["previous_version"] = previousVersion!,
                    [Constants.LaunchVersionKey] = version!,
                });
        }

        private static string? ReadLaunchVersion()
        {
            try
            {
                var context = LaunchContextProvider?.Invoke();
                return context != null && context.TryGetValue(Constants.LaunchVersionKey, out var v)
                    ? (v as string)?.Trim()
                    : null;
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.LaunchContextProviderThrew(ex));
                return null;
            }
        }

        // Fires install_referrer_received exactly once per install. Cache
        // file presence alone isn't enough. On first launch the bridge may
        // write the cache after Init has already run, so the event must be
        // dispatched at the next Init that observes a cache hit. The on-disk
        // "sent" marker provides idempotency across that boundary.
        private static void FireInstallReferrerReceivedOnce(AudienceConfig config, string installReferrer)
        {
            var sentFile = AudiencePaths.InstallReferrerSentFile(config.PersistentDataPath!);
            if (File.Exists(sentFile)) return;

            TrackSdkEvent(BuiltInEvents.InstallReferrerReceived, new Dictionary<string, object>
            {
                ["install_referrer"] = installReferrer,
            });

            try
            {
                var dir = Path.GetDirectoryName(sentFile);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(sentFile, string.Empty);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Marker write failed. The event will re-fire on the next
                // launch. Pipeline-side dedup or the cost of one duplicate is
                // less bad than never sending the event at all.
                Log.Warn(AudienceLogs.InstallReferrerSentMarkerWriteFailed(ex));
            }
        }

        // Mirrors AttributionContext.AttStatusToString in the Unity layer; defined
        // here so the Core assembly has no dependency on the Unity assembly.
        private static string AttStatusToString(int status)
        {
            switch (status)
            {
                case 0: return "notDetermined";
                case 1: return "restricted";
                case 2: return "denied";
                case 3: return "authorized";
                default: return "unknown";
            }
        }

        // Fires tracking_authorization_changed when the ATT status differs from
        // the last-persisted observation. knownStatus skips the native re-read
        // when the caller already has the resolved value (e.g. after
        // RequestTrackingAuthorizationAsync resolves).
        //
        // First observation (no file): persists the baseline and returns without
        // firing. game_launch already captures the initial state on that Init.
        private static void CheckAndFireAttStatusChanged(
            AudienceConfig config,
            ConsentLevel consent,
            int? knownStatus = null)
        {
            if (!config.EnableMobileAttribution) return;
            if (!consent.CanTrack()) return;

            int currentStatus;
            if (knownStatus.HasValue)
            {
                currentStatus = knownStatus.Value;
            }
            else
            {
                var provider = MobileATTStatusProvider;
                if (provider == null) return;
                int? raw;
                try { raw = provider(); }
                catch (Exception ex) { Log.Warn(AudienceLogs.ATTStatusProviderThrew(ex)); return; }
                if (!raw.HasValue) return;
                currentStatus = raw.Value;
            }

            var previous = AttStatusStore.Load(config.PersistentDataPath!);

            if (previous == currentStatus) return;

            AttStatusStore.Save(config.PersistentDataPath!, currentStatus);

            if (!previous.HasValue)
                return; // first observation: no transition to report

            var props = new Dictionary<string, object>
            {
                ["previous_status"] = AttStatusToString(previous.Value),
                ["new_status"] = AttStatusToString(currentStatus),
            };

            if (currentStatus == 3 && consent.CanIdentify())
            {
                try
                {
                    var idfa = MobileIDFAProvider?.Invoke();
                    if (!string.IsNullOrEmpty(idfa))
                        props["idfa"] = idfa!;
                }
                catch (Exception ex) { Log.Warn(AudienceLogs.ATTIDFAProviderThrew(ex)); }
            }

            TrackSdkEvent(BuiltInEvents.TrackingAuthorizationChanged, props);
        }
    }
}
