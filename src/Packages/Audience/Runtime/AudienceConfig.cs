#nullable enable

using System;

namespace Immutable.Audience
{
    /// <summary>
    /// Configuration passed to <see cref="ImmutableAudience.Init"/>.
    /// </summary>
    public class AudienceConfig
    {
        /// <summary>
        /// Studio API key issued by Immutable Hub.
        /// </summary>
        /// <remarks>
        /// Required. <see cref="ImmutableAudience.Init"/> throws if null or empty.
        /// </remarks>
        public string? PublishableKey { get; set; }

        /// <summary>
        /// Override the default API base URL.
        /// </summary>
        /// <remarks>
        /// When null, all events are sent to the production backend. Set
        /// explicitly to target a different backend (e.g. an internal dev
        /// environment).
        /// </remarks>
        public string? BaseUrl { get; set; }

        /// <summary>
        /// Enables test mode. When <c>true</c>, all events are tagged with
        /// <c>test: true</c> so the backend can filter them from production
        /// analytics. Default <c>false</c>.
        /// </summary>
        /// <remarks>
        /// Events sent while the game runs in the Unity Editor are always marked
        /// as test traffic, whatever this is set to. In a build, this setting decides.
        /// </remarks>
        public bool TestMode { get; set; } = false;

        /// <summary>
        /// Initial consent level.
        /// </summary>
        /// <remarks>
        /// If the SDK persisted a different level on a previous launch, that
        /// persisted level overrides this default at
        /// <see cref="ImmutableAudience.Init"/>.
        /// </remarks>
        public ConsentLevel Consent { get; set; } = ConsentLevel.None;

        /// <summary>
        /// Distribution platform the game is running on.
        /// </summary>
        /// <seealso cref="DistributionPlatforms"/>
        public string? DistributionPlatform { get; set; }

        /// <summary>
        /// Whether the SDK emits debug log lines for every event, flush,
        /// and consent change.
        /// </summary>
        public bool Debug { get; set; } = false;

        /// <summary>
        /// Opts into mobile install-attribution signals (iOS ATT / IDFA /
        /// SKAdNetwork, Android Advertising ID / Install Referrer). Default
        /// <c>false</c>.
        /// </summary>
        /// <remarks>
        /// Two gates control attribution; both must be set for any data to
        /// ship:
        ///
        /// 1. Build-time: add <c>AUDIENCE_MOBILE_ATTRIBUTION</c> to Player
        ///    Settings → Other Settings → Scripting Define Symbols, or use the
        ///    toggles on an <c>AudienceMobileBuildSettings</c> asset. Controls
        ///    whether the attribution code is compiled in and wired, and the
        ///    iOS Privacy Manifest variant (<c>NSPrivacyTracking</c>).
        ///
        /// 2. Runtime: this flag. Controls whether attribution data is
        ///    collected at runtime. Without the define, it has no effect.
        ///
        /// Studios who set neither run no attribution code and ship
        /// <c>NSPrivacyTracking = false</c>.
        ///
        /// Consent is a third gate. The ATT status and SKAdNetwork registration
        /// need <see cref="ConsentLevel.Anonymous"/>. The IDFA, the Android
        /// advertising id and the install referrer are read and fetched only at
        /// <see cref="ConsentLevel.Full"/>.
        ///
        /// The Android AD_ID permission does not depend on the define. It
        /// comes from the studio adding <c>play-services-ads-identifier</c>,
        /// which the Android advertising id also needs.
        /// </remarks>
        public bool EnableMobileAttribution { get; set; } = false;

        /// <summary>
        /// SKAdNetwork IDs the iOS post-processor injects into <c>Info.plist</c>
        /// at build time. Ignored on Android.
        /// </summary>
        /// <remarks>
        /// Read only when <see cref="EnableMobileAttribution"/> and the
        /// <c>AUDIENCE_MOBILE_ATTRIBUTION</c> scripting define are both set.
        /// </remarks>
        public string[]? SKAdNetworkIds { get; set; }

        /// <summary>
        /// Switches and limits for events the SDK sends on its own. Change the
        /// groups in place, for example
        /// <c>config.Autocapture.Scenes.Enabled = false</c>.
        /// </summary>
        /// <remarks>
        /// Read once at <see cref="ImmutableAudience.Init"/>. Later edits are ignored.
        /// </remarks>
        public AutocaptureConfig Autocapture { get; } = new AutocaptureConfig();

        /// <summary>
        /// Interval between automatic flushes to the backend, in seconds.
        /// </summary>
        public int FlushIntervalSeconds { get; set; } = Constants.DefaultFlushIntervalSeconds;

        /// <summary>
        /// Queued-event threshold that triggers an automatic flush before the
        /// next interval tick.
        /// </summary>
        public int FlushSize { get; set; } = Constants.DefaultFlushSize;

        /// <summary>
        /// Callback fired when the SDK encounters a recoverable failure.
        /// </summary>
        /// <remarks>
        /// Exceptions thrown from the callback are swallowed so a bad handler
        /// cannot wedge the SDK.
        /// </remarks>
        public Action<AudienceError>? OnError { get; set; }

        /// <summary>
        /// Directory the SDK uses for identity, consent, and queued events.
        /// Usually populated automatically by Unity hooks.
        /// </summary>
        public string? PersistentDataPath { get; set; }

        /// <summary>
        /// Maximum time <see cref="ImmutableAudience.Shutdown"/> waits for
        /// the final flush, in milliseconds.
        /// </summary>
        public int ShutdownFlushTimeoutMs { get; set; } = 2_000;

        // Test seam for HttpTransport. Not part of the public API.
        internal System.Net.Http.HttpMessageHandler? HttpHandler { get; set; }
    }
}
