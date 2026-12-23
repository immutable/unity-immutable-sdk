#nullable enable

using System.Collections.Generic;

namespace Immutable.Audience
{
    // One read of the Android advertising id, made in this process.
    internal readonly struct AdIdReading
    {
        // Android 12+ returns this after the player deletes their id.
        internal const string DeletedId = "00000000-0000-0000-0000-000000000000";

        internal readonly string? Gaid;
        internal readonly bool LimitAdTracking;

        internal AdIdReading(string? gaid, bool limitAdTracking)
        {
            Gaid = gaid;
            LimitAdTracking = limitAdTracking;
        }

        // The flag always ships so the pipeline can tell "opted out" from "not read".
        internal void AddTo(IDictionary<string, object> props)
        {
            var limited = LimitAdTracking || Gaid == DeletedId;
            if (!limited && !string.IsNullOrEmpty(Gaid))
                props["gaid"] = Gaid!;
            props["gaid_limit_ad_tracking"] = limited;
        }
    }
}
