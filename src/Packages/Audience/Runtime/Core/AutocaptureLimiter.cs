#nullable enable

using System;
using System.Collections.Generic;

namespace Immutable.Audience
{
    internal enum AutocaptureGroup
    {
        Scenes,
        FirstLaunch,
        AppUpdated,
    }

    internal static class AutocaptureGroups
    {
        // Lowest consent a group may capture at. A group that carries free text
        // must need Full. Never None, which would capture with no consent.
        internal static ConsentLevel MinimumConsent(AutocaptureGroup group) => group switch
        {
            AutocaptureGroup.Scenes => ConsentLevel.Anonymous,
            AutocaptureGroup.FirstLaunch => ConsentLevel.Anonymous,
            AutocaptureGroup.AppUpdated => ConsentLevel.Anonymous,
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Unhandled AutocaptureGroup"),
        };
    }

    /// <summary>
    /// Decides whether an automatic event may be captured: group switch,
    /// minimum consent, session sampling, then a per-session cap.
    /// </summary>
    /// <remarks>
    /// Settings are copied at construction, so later edits to the config
    /// object have no effect. A new session id starts a fresh cap and a
    /// fresh sampling decision.
    /// </remarks>
    internal sealed class AutocaptureLimiter
    {
        private readonly Dictionary<AutocaptureGroup, (bool enabled, int max, double rate)> _settings;
        private readonly Dictionary<AutocaptureGroup, SessionState> _sessions =
            new Dictionary<AutocaptureGroup, SessionState>();
        private readonly object _lock = new object();

        internal AutocaptureLimiter(AutocaptureConfig config)
        {
            _settings = new Dictionary<AutocaptureGroup, (bool, int, double)>
            {
                [AutocaptureGroup.Scenes] = Snapshot(config.Scenes),
                [AutocaptureGroup.FirstLaunch] = Snapshot(config.FirstLaunch),
                [AutocaptureGroup.AppUpdated] = Snapshot(config.AppUpdated),
            };
        }

        /// <summary>
        /// Attempts to capture one event for <paramref name="group"/>.
        /// </summary>
        /// <returns>
        /// <c>allowed</c>: true if the event may be captured.
        /// <c>firstTimeLimited</c>: true on the first event dropped by the cap
        /// in a session, so the caller can log once rather than per drop.
        /// </returns>
        internal (bool allowed, bool firstTimeLimited) TryAdmit(
            AutocaptureGroup group, ConsentLevel consent, string? sessionId)
        {
            if (!_settings.TryGetValue(group, out var settings) || !settings.enabled)
                return (false, false);
            if (consent < AutocaptureGroups.MinimumConsent(group))
                return (false, false);

            var key = sessionId ?? string.Empty;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(group, out var session))
                {
                    session = new SessionState();
                    _sessions[group] = session;
                }

                if (session.SessionId != key)
                {
                    session.SessionId = key;
                    session.Count = 0;
                    session.CapWarned = false;
                    session.SampledIn = IsSampledIn(settings.rate, key, group);
                }

                if (!session.SampledIn) return (false, false);

                if (session.Count >= settings.max)
                {
                    var first = !session.CapWarned;
                    session.CapWarned = true;
                    return (false, first);
                }

                session.Count++;
                return (true, false);
            }
        }

        private static (bool enabled, int max, double rate) Snapshot(AutocaptureGroupConfig group) => (
            group.Enabled,
            Math.Max(0, group.MaxEventsPerSession),
            double.IsNaN(group.SessionSampleRate) ? 0 : Math.Min(1, Math.Max(0, group.SessionSampleRate)));

        private static bool IsSampledIn(double rate, string sessionId, AutocaptureGroup group)
        {
            if (rate >= 1) return true;
            if (rate <= 0) return false;
            return Bucket(sessionId, group) < rate;
        }

        // Stable position in [0, 1) for a session and group. string.GetHashCode
        // varies by runtime, so this hashes the characters itself.
        private static double Bucket(string sessionId, AutocaptureGroup group)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (var c in sessionId)
                {
                    h ^= c;
                    h *= 16777619;
                }
                h ^= (uint)group;
                h *= 16777619;

                h ^= h >> 16;
                h *= 0x85ebca6b;
                h ^= h >> 13;
                h *= 0xc2b2ae35;
                h ^= h >> 16;
                return h / 4294967296.0;
            }
        }

        private sealed class SessionState
        {
            internal string? SessionId;
            internal int Count;
            internal bool SampledIn;
            internal bool CapWarned;
        }
    }
}
