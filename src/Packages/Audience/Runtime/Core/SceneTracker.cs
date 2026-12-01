#nullable enable

using System.Collections.Generic;

namespace Immutable.Audience
{
    /// <summary>
    /// Remembers which scene is the current screen and which additive scenes
    /// were reported as loaded, so a close can be reported and a load can say
    /// where the player came from.
    /// </summary>
    /// <remarks>
    /// Loads are recorded even before Init or while a group is off, so
    /// previous scene names stay right. A scene is tracked for its close only
    /// once its load event was sent, so every unload event has a matching load.
    /// </remarks>
    internal sealed class SceneTracker
    {
        private readonly object _lock = new object();
        private readonly Dictionary<int, string> _additive = new Dictionary<int, string>();
        private string? _screen;

        /// <summary>
        /// Records a load and returns the screen that was current before it.
        /// A single-mode load becomes the current screen; an additive one does not.
        /// </summary>
        internal string? RecordLoad(string sceneName, bool additive)
        {
            lock (_lock)
            {
                var previous = _screen;
                if (!additive) _screen = sceneName;
                return previous;
            }
        }

        /// <summary>
        /// Starts tracking an additive scene whose load event was sent.
        /// </summary>
        internal void TrackAdditive(int handle, string sceneName)
        {
            lock (_lock) { _additive[handle] = sceneName; }
        }

        /// <summary>
        /// True, with the scene's name, when the unloaded scene was a tracked
        /// additive one. Single-mode scenes are replaced by the next load, which
        /// the next load event already reports.
        /// </summary>
        internal bool TryRecordUnload(int handle, out string sceneName)
        {
            lock (_lock)
            {
                // TryGetValue then Remove: Remove(key, out value) is missing from the .NET Framework profile.
                if (_additive.TryGetValue(handle, out var tracked))
                {
                    _additive.Remove(handle);
                    sceneName = tracked;
                    return true;
                }
            }
            sceneName = string.Empty;
            return false;
        }

        /// <summary>
        /// Forgets tracked additive scenes. Their loads belong to a session that ended.
        /// </summary>
        internal void ForgetAdditive()
        {
            lock (_lock) { _additive.Clear(); }
        }

        /// <summary>
        /// Forgets everything, including the current screen. Used when consent drops
        /// below what scene events need, so nothing seen then can surface later.
        /// </summary>
        internal void Reset()
        {
            lock (_lock)
            {
                _screen = null;
                _additive.Clear();
            }
        }
    }
}
