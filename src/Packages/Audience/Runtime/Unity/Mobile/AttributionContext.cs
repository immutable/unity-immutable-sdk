#nullable enable

using System.Collections.Generic;

namespace Immutable.Audience.Unity.Mobile
{
    // Builds the platform attribution snapshot that ships on game_launch when
    // EnableMobileAttribution is true.
    //
    // includeAdIds is true only at Full consent. Below it nothing but the ATT
    // status is read: no IDFA.
    //
    // iOS: ATT status is always read; IDFA is only included when status is
    // authorized (Apple returns the all-zeros UUID otherwise, which the native
    // bridge filters to null).
    //
    // Android: nothing here. The advertising id is read fresh on every launch by
    // GAIDBridge, and game_launch is held for it (see ImmutableAudience.MobileAdIdReadProvider).
    internal static class AttributionContext
    {
        // Maps Apple's ATTrackingManagerAuthorizationStatus to the wire
        // strings the analytics pipeline expects. Stable values shared with
        // backend dashboards.
        internal static string AttStatusToString(int status)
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

        // Returns a possibly-empty dict (never null) so callers can merge unconditionally.
        internal static IReadOnlyDictionary<string, object> Capture(bool includeAdIds)
        {
            var props = new Dictionary<string, object>();

#if UNITY_IOS || UNITY_EDITOR
            // Compiled in on iOS device builds AND in the editor (any target)
            // so AttributionContextTests can drive Capture() via the ATTBridge
            // test seams. Excluded on real Android device builds so attStatus
            // never ships there. Native ATTBridge calls are themselves gated
            // by #if UNITY_IOS, so non-iOS editor targets get the safe stubs.
            var status = ATTBridge.GetStatus();
            props["att_status"] = AttStatusToString(status);

            // Only ship IDFA when the user has authorized tracking. The native
            // bridge already returns null for the zero-UUID case, but gating
            // here makes the contract explicit and survives a future native
            // change.
            if (includeAdIds && status == 3)
            {
                var idfa = ATTBridge.GetIDFA();
                if (!string.IsNullOrEmpty(idfa))
                    props["idfa"] = idfa!;
            }
#endif

            return props;
        }
    }
}
