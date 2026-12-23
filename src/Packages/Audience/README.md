# Immutable Audience

Typed C# tracking SDK for Unity games. Captures `game_launch`, `session_start` / `session_heartbeat` / `session_end`, `scene_loaded` / `scene_unloaded`, `first_launch` and `app_updated` automatically, and `button_clicked` for UI buttons when you switch it on (switches and per-session caps in `AudienceConfig.Autocapture`); predefined events (`Progression`, `Resource`, `Purchase`, `AchievementUnlocked`, `MilestoneReached`) and custom events on demand.

> **Status:** alpha. APIs and behavior may change between releases.

## Install

In Unity, open **Window → Package Manager**, click **+ → Add package from git URL...**, and paste:

```
https://github.com/immutable/unity-immutable-sdk.git?path=src/Packages/Audience#main
```

For reproducible builds, replace `#main` with a release tag or a specific commit SHA.

Requires Unity 2021.3 or later. Works under Mono and IL2CPP. Supported platforms: Android, iOS, Windows 10+ (64-bit), macOS, Linux (64-bit).

## First event

```csharp
using Immutable.Audience;
using UnityEngine;

public static class Analytics
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Init()
    {
        ImmutableAudience.Init(new AudienceConfig
        {
            PublishableKey = "YOUR_PUBLISHABLE_KEY",
            Consent = ConsentLevel.Anonymous,
            DistributionPlatform = DistributionPlatforms.Steam,
            Debug = true,
        });

        ImmutableAudience.Track(new Purchase { Currency = "USD", Value = "9.99" });
    }
}
```

Press Play; `ImmutableAudience.Initialized` returns `true` and `AnonymousId` becomes a non-null GUID. The SDK warns to the Unity Console with prefix `[ImmutableAudience]` only on errors.

## Withdrawing consent

`SetConsent(ConsentLevel.None)` deletes the anonymous ID, the device ID, and the cached Android advertising ID, install referrer and iOS ATT status. Moving from Full to Anonymous deletes the cached Android advertising ID and install referrer, since the SDK reads ad IDs only at Full. A fetch still running at that moment writes nothing. `Init` repeats the cleanup when the saved consent level is Anonymous or None, which also removes leftovers from older versions. Events already queued are not deleted.

## Deleting a player's data

`ImmutableAudience.EraseAndStop()` is for an in-game "delete my data" control. It sets consent to `None` (the backend is told, and the call is retried if it fails, unless consent was already `None`), deletes the anonymous ID and the device ID, and drops every event not yet sent. Call `FlushAsync` first to keep queued events. The pending consent call in `imtbl_audience/consent_sync` is left in place on purpose, so the backend is still told; it holds the anonymous ID until the backend accepts it. It deletes this device's copy only: data already sent stays until your own server calls the erase endpoint with your secret key. Read `ImmutableAudience.AnonymousId` before the call: it returns null afterwards, and your own server needs it (or your `userId`) to ask for the erase. It does nothing before `Init`, and is safe to call again. If the OS refuses to delete a file, such as a locked one, it stays on disk and `OnError` reports `EraseFailed`. That covers the identity file, queued event files and cached advertising ID files. The SDK remembers the files it could not delete in `imtbl_audience/erase_pending`. It never sends a queued event file on that list, reuses the identity file, or reads a cached advertising ID or install referrer file on it, and it tries to delete them again at each launch and before consent is raised above `None`. If the list itself cannot be saved (a read-only data folder), the SDK keeps it in memory for the rest of the run, and `OnError` says a later launch cannot try again. A file that stays locked forever stays on disk but is never read or sent. The list also holds a queued event file that was sent but could not be deleted afterwards, so it is not sent twice, `FlushAsync` still finishes, and `QueueSize` does not count it. It holds a consent call the backend has answered in the same way: a stuck file never holds back a newer consent call, such as an opt-out, and is not sent again after a restart. Neither is an erase, so neither raises `EraseFailed`; the SDK only logs a warning and deletes the file at the next launch. Events captured after the erase are sent as usual. The saved `None` also applies at the next launch, so the player stays opted out until you call `SetConsent` again. `Reset` is different: it logs the player out and keeps tracking.

## Test traffic

Events sent from the Unity Editor are marked as test traffic automatically, so they stay out of your live numbers; in a build, `AudienceConfig.TestMode` decides.

## Install wizard

The wizard opens by itself the first time a project loads the package without an `ImmutableAudience.Init` call in its scripts, once per user. To open it any time, use **Tools > Immutable > Audience > Install Wizard**. It checks your publishable key, sends one test message to the server, and gives you the `ImmutableAudience.Init` code for your consent level, either to copy or as a ready-made setup script. It also looks through your scripts and your own packages for an Init call and a leftover `TestMode`. It only reads your project. The one exception is **Create script for me**, which saves `Assets/AudienceSetup.cs` when you click it.

## What the SDK sends

What leaves the device depends on three switches.

- **Consent:** `ConsentLevel.None`, `Anonymous` or `Full`.
- **Define:** the `AUDIENCE_MOBILE_ATTRIBUTION` scripting define. Set it in Player Settings, or with the **Enable for iOS** and **Enable for Android** toggles on an `AudienceMobileBuildSettings` asset.
- **Switch:** `AudienceConfig.EnableMobileAttribution` (default `false`).

Windows, macOS and Linux send none of the mobile attribution data below.

| Data | None | Anonymous | Full | Also needs |
| --- | --- | --- | --- | --- |
| Any event | not sent | sent with `anonymousId` and `deviceId` | also `userId` after `Identify` | |
| `att_status` (iOS) on `game_launch` | no | yes | yes | define, switch |
| `skan_registered` on the `game_launch` that registers SKAdNetwork, once (iOS) | no | yes | yes | define, switch |
| `gaid_limit_ad_tracking` (Android) on `game_launch` | no | no | yes, if the read finishes in time | define, switch, `play-services-ads-identifier` |
| `idfa` (iOS) on `game_launch` | no | no | yes, if ATT is authorized | define, switch |
| `gaid` (Android) on `game_launch` | no | no | yes, if the read finishes in time, unless limit ad tracking is on | define, switch, `play-services-ads-identifier` |
| `install_referrer_received` (Android), once per install | no | no | yes, usually from the second launch | define, switch |
| `tracking_authorization_changed` (iOS), when the ATT status changes | no | yes, without `idfa` | yes, with `idfa` if ATT is authorized | define, switch |

- **Events captured earlier are still sent.** The consent level is recorded when an event is captured. Events queued before `SetConsent(None)` keep that level and are still sent; `EraseAndStop()` drops them.
- **`SetConsent(None)`** deletes the anonymous ID and the device ID. If the identity file cannot be deleted, `OnError` reports `EraseFailed` and the file is remembered and never reused, as after `EraseAndStop()`. `Init` deletes any that survived when the saved consent is `None`. A cached ad ID or install referrer file that cannot be deleted, here or at `Init`, is reported and remembered the same way: it is never read, and the next `Init` deletes it again.
- **Below Full the SDK reads no ad ID.** At Anonymous it reads the ATT status and registers SKAdNetwork, and nothing else: no IDFA read, no Android advertising ID fetch (so no `gaid_limit_ad_tracking` either, which comes from the same call), no install referrer fetch. Ad IDs are read and fetched only at Full. The Android install referrer is saved in the SDK's `imtbl_audience` folder under `persistentDataPath` and deleted when consent drops below Full. The Android advertising ID is never saved. Older versions did save it in a `gaid` file there, which the SDK still deletes when consent drops below Full and on `EraseAndStop()`.
- **Ad IDs arrive from the next launch after consent is raised to Full.** `game_launch` and the ID lookups run once, at `Init`, so raising consent during a run adds no ad IDs until the next launch.
- **The Android advertising ID is read fresh on every launch.** At Full, `Init` reads it on a background thread and holds `game_launch` for up to 5 seconds while the read finishes. The event keeps its original timestamp. Only a value read in this launch is sent, and never one from an earlier launch. If the read fails or times out, `game_launch` carries neither `gaid` nor `gaid_limit_ad_tracking`. An ID of all zeros (Android 12+ after the player deletes it) is sent as `gaid_limit_ad_tracking: true` with no `gaid`. A held `game_launch` is sent at once, without the ID, when the game pauses or goes to the background, on `FlushAsync` and on `Shutdown`. It is sent without the ID if consent drops to Anonymous, and dropped on `SetConsent(None)`, `EraseAndStop()` and `Reset()`. The Android install referrer still arrives from the second launch, because it comes from a cache.
- **`idfv` and `android_id` are no longer sent.** Earlier versions added them to every `game_launch` at Anonymous and Full.
- **`RequestTrackingAuthorizationAsync`** shows Apple's prompt at any consent level, and whatever the switch. The SDK never calls it itself, and logs a warning when it is called in a state where it will not use the IDFA.
- **A consent change reaches the backend even if the player is offline.** Each `SetConsent` call is saved in the SDK's `imtbl_audience/consent_sync` folder before it is sent, and deleted when the backend accepts it. If the request fails, or the game closes first, it is sent again while the game runs and at the next `Init`, oldest first, so the backend ends on the player's latest choice. Network errors, timeouts, 408, 429 and 5xx are retried; any other error response drops the call. `OnError` reports `ConsentSyncFailed` once per call and launch, not on every retry. The file holds only the consent level, the source and the anonymous ID the change applies to, so that ID stays on disk until the backend accepts the call, even after `SetConsent(None)` has deleted it elsewhere. `Reset`, `SetConsent(None)`, `EraseAndStop()` and the purge of queued events leave the file in place, because the backend still has to be told. A call older than 30 days is dropped.

## Documentation

- Integration guide and API reference: <https://docs.immutable.com/docs/products/audience/unity-sdk>
- Sample Unity project: [`examples/audience`](https://github.com/immutable/unity-immutable-sdk/tree/main/examples/audience)

## Android dependencies

Mobile install attribution (the `AUDIENCE_MOBILE_ATTRIBUTION` define) needs the Google Play Install Referrer Library. The package does **not** bundle it as a prebuilt `.aar` — bundled AARs can't be de-duplicated by Gradle, so shipping `installreferrer-2.2.aar` directly caused class/version conflicts when a game already pulled in the same library via another SDK. Instead it's resolved from Maven:

| Dependency | Version | Source |
| --- | --- | --- |
| `com.android.installreferrer:installreferrer` | 2.2 | [maven.google.com](https://maven.google.com/web/index.html#com.android.installreferrer:installreferrer:2.2) |

**With [EDM4U](https://github.com/googlesamples/unity-jar-resolver) (recommended):** no action needed. `Editor/ImmutableAudienceDependencies.xml` declares the dependency and EDM4U's Android Resolver fetches it, resolving any version conflict with other SDKs to a single highest version. Install EDM4U as a project prerequisite — do not embed a second copy.

**Without EDM4U:** add the dependency to your `Assets/Plugins/Android/mainTemplate.gradle`:

```gradle
dependencies {
    implementation 'com.android.installreferrer:installreferrer:2.2'
}
```

`Runtime/Plugins/Android/proguard-user.txt` ships explicit R8 keep rules for the Install Referrer Library; Unity's gradle build merges them regardless of how the dependency is resolved.

`play-services-ads-identifier` (GAID) is intentionally left for the studio to add, so games that don't collect the advertising ID never declare the `AD_ID` permission.

Before tagging a release, check `maven.google.com` for a newer version and bump the pinned version above and in `ImmutableAudienceDependencies.xml` if needed.

## License

See the repository [LICENSE](https://github.com/immutable/unity-immutable-sdk/blob/main/LICENSE.md).
