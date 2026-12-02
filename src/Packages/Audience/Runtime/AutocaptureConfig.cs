#nullable enable

namespace Immutable.Audience
{
    /// <summary>
    /// Switches and volume limits for events the SDK sends on its own, with
    /// no game code. Change it in place on <see cref="AudienceConfig.Autocapture"/>.
    /// </summary>
    /// <remarks>
    /// Each group also has a minimum consent level that cannot be changed.
    /// Nothing is captured below it. Read once at <see cref="ImmutableAudience.Init"/>.
    /// The event names are fixed. A game that already sends an event with one of
    /// these names through <c>Track</c> should remove its own call or switch the
    /// group off, or both versions will arrive. While the group is on, the SDK
    /// logs one warning per name when it sees such a call. The game's event is
    /// still sent.
    /// </remarks>
    public class AutocaptureConfig
    {
        /// <summary>
        /// Sends a <c>scene_loaded</c> event each time a scene loads, with
        /// <c>scene_name</c>, <c>load_mode</c> (<c>single</c> or <c>additive</c>)
        /// and <c>previous_scene_name</c> (the screen that was current, which is
        /// the last single-mode scene; left out for the first one). Also sends
        /// <c>scene_unloaded</c> with <c>scene_name</c> and <c>load_mode</c>
        /// (always <c>additive</c> for now) when a scene that was loaded
        /// additively is unloaded. Needs <see cref="ConsentLevel.Anonymous"/>.
        /// On by default, at most 50 events per session across both.
        /// </summary>
        /// <remarks>
        /// A single-mode load replaces the old scene without an unload event;
        /// the new <c>scene_loaded</c> reports the move. Scenes that load before
        /// <see cref="ImmutableAudience.Init"/> are not reported, but they still
        /// set <c>previous_scene_name</c> unless consent starts below Anonymous.
        /// A game that only loads scenes additively keeps seeing its first
        /// single-mode scene as the previous screen. Panels and objects inside a
        /// scene are not scenes and are not captured. Scene names are sent as they
        /// are, so do not put player data in the names of scenes created at
        /// runtime, or switch the group off.
        /// </remarks>
        public AutocaptureGroupConfig Scenes { get; } = new AutocaptureGroupConfig();

        /// <summary>
        /// Sends a <c>first_launch</c> event once per install: on the first launch
        /// with this SDK on a device that has no earlier SDK data. Needs
        /// <see cref="ConsentLevel.Anonymous"/>. On by default.
        /// </summary>
        /// <remarks>
        /// A game that adds the SDK for the first time reports every player on
        /// their next launch, including players who installed it long ago, so
        /// the first day's count is not a count of new installs. Leave
        /// <c>SessionSampleRate</c> at 1: a player sampled out never sends it later.
        /// If consent is below Anonymous when <see cref="ImmutableAudience.Init"/>
        /// runs on that first launch, the event is held and sent when consent
        /// rises later in the same run of the game. The launch is recorded at
        /// any consent level, so a player who never consents, or who quits
        /// first, never sends it. Players who already ran an older SDK version
        /// are recorded without an event.
        /// Reinstalling clears the data folder on mobile, so the event sends
        /// again; on desktop the folder usually survives. Needs the game
        /// version, which the Unity layer supplies.
        /// </remarks>
        public AutocaptureGroupConfig FirstLaunch { get; } = new AutocaptureGroupConfig { MaxEventsPerSession = 1 };

        /// <summary>
        /// Sends an <c>app_updated</c> event on the first launch after the
        /// game version changes, with <c>previous_version</c> and
        /// <c>version</c>, the same key <c>game_launch</c> uses. Needs <see cref="ConsentLevel.Anonymous"/>.
        /// On by default.
        /// </summary>
        /// <remarks>
        /// Compares the Player Settings version string, so builds that keep
        /// the same version send nothing. A downgrade also sends the event.
        /// Leave <c>SessionSampleRate</c> at 1: a player sampled out never sends it later.
        /// If consent is below Anonymous when <see cref="ImmutableAudience.Init"/>
        /// runs on that launch, the event is held and sent when consent rises
        /// later in the same run of the game, and never otherwise. Needs the
        /// game version, which the Unity layer supplies.
        /// </remarks>
        public AutocaptureGroupConfig AppUpdated { get; } = new AutocaptureGroupConfig { MaxEventsPerSession = 1 };

        /// <summary>
        /// Sends a <c>button_clicked</c> event when a player presses a Unity UI
        /// button (<c>UnityEngine.UI.Button</c>) or a UI Toolkit
        /// <c>Button</c>, with <c>element_id</c> (the button's GameObject or
        /// <c>VisualElement</c> name), <c>element_type</c> (always
        /// <c>button</c>) and <c>scene_name</c> (the scene the button is in).
        /// Needs <see cref="ConsentLevel.Anonymous"/>. <b>Off by
        /// default</b>: set <see cref="AutocaptureGroupConfig.Enabled"/> to
        /// <c>true</c> to switch it on. At most 50 events per session.
        /// </summary>
        /// <remarks>
        /// Name your buttons: a generic name such as <c>Button (1)</c> says
        /// nothing, and the scene only helps tell apart names that repeat across
        /// screens, like <c>Back</c>. The label text is never sent, only the name,
        /// so button names can reveal unreleased content
        /// (<c>BuyDragonSwordButton</c>): name buttons accordingly, or leave the
        /// group off. A button in a canvas or document kept with
        /// <c>DontDestroyOnLoad</c> reports the active scene, and
        /// <c>scene_name</c> is left out if that has no name. A UI Toolkit
        /// document added after the SDK started also reports the active scene
        /// until the next scene load. A UI Toolkit button with no
        /// <c>name</c> is skipped, because its click would say nothing about
        /// which button it was. UI Toolkit covers every button on a hooked
        /// panel, including ones added later, and keyboard or gamepad presses.
        /// A uGUI button is hooked when the SDK starts and on each scene load,
        /// so one created later (an instantiated prefab, for example) is picked
        /// up at the next scene load. Each half needs its package in the
        /// project, uGUI or the UI Toolkit module, and is skipped if it is
        /// missing. A game that already sends <c>button_clicked</c> through
        /// <c>Track</c> should remove its call or leave this group off, or both
        /// versions will arrive.
        /// </remarks>
        public AutocaptureGroupConfig ButtonClicks { get; } = new AutocaptureGroupConfig { Enabled = false };
    }

    /// <summary>
    /// Switch and volume limits for one autocapture group.
    /// </summary>
    public class AutocaptureGroupConfig
    {
        /// <summary>
        /// Whether the group captures. Default <c>true</c>.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Most events the group sends per session; later ones are dropped.
        /// There is no unlimited setting, and 0 or less captures nothing.
        /// </summary>
        public int MaxEventsPerSession { get; set; } = Constants.DefaultAutocapturePerSession;

        /// <summary>
        /// Share of sessions that send this group's events, from 0 to 1.
        /// Decided once per session, so a sampled session keeps its whole
        /// journey. Values outside 0 to 1 are clamped and NaN counts as 0.
        /// Default 1 (every session).
        /// </summary>
        public double SessionSampleRate { get; set; } = 1.0;
    }
}
