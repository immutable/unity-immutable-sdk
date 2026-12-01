#nullable enable

using System;
using System.Collections.Generic;

namespace Immutable.Audience
{
    /// <summary>
    /// Holds automatic events that were decided while consent was too low, so
    /// they can be sent if consent rises during the same launch.
    /// </summary>
    /// <remarks>
    /// In memory only. Nothing is written to disk and nothing survives a
    /// shutdown, so a player who never consents sends nothing and a later
    /// launch cannot replay a stale event.
    /// </remarks>
    internal sealed class PendingAutocapture
    {
        internal readonly struct Item
        {
            internal readonly AutocaptureGroup Group;
            internal readonly string EventName;
            internal readonly Dictionary<string, object>? Properties;

            internal Item(AutocaptureGroup group, string eventName, Dictionary<string, object>? properties)
            {
                Group = group;
                EventName = eventName;
                Properties = properties;
            }
        }

        private readonly object _lock = new object();
        private readonly List<Item> _items = new List<Item>();

        // The level is read inside the lock, so a consent upgrade cannot land
        // between the check and the hold and leave the event stranded.
        internal bool TryHold(
            Func<ConsentLevel> currentLevel, AutocaptureGroup group, string eventName,
            Dictionary<string, object>? properties)
        {
            lock (_lock)
            {
                if (currentLevel() >= AutocaptureGroups.MinimumConsent(group)) return false;
                _items.Add(new Item(group, eventName, properties));
                return true;
            }
        }

        internal Item[] TakeAll()
        {
            lock (_lock)
            {
                var taken = _items.ToArray();
                _items.Clear();
                return taken;
            }
        }

        internal void Clear()
        {
            lock (_lock) _items.Clear();
        }
    }
}
