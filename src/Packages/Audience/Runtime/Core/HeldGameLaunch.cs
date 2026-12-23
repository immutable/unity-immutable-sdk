#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;

namespace Immutable.Audience
{
    // A game_launch waiting for the advertising id read to finish. It is sent once: with the
    // id when the read succeeds in time, without it on a failure, the deadline or an early
    // release, and never when dropped.
    internal sealed class HeldGameLaunch
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, object> _properties;
        private readonly Action<Dictionary<string, object>> _send;
        private readonly int _waitMs;
        private Timer? _deadline;
        private bool _done;

        internal HeldGameLaunch(Dictionary<string, object> properties, Action<Dictionary<string, object>> send, int waitMs)
        {
            _properties = properties;
            _send = send;
            _waitMs = waitMs;
        }

        // startRead calls its argument once with the result, null when the read failed.
        internal void Start(Action<Action<AdIdReading?>> startRead)
        {
            lock (_gate)
            {
                if (_done) return;
                _deadline = new Timer(_ => Complete(null), null, _waitMs, Timeout.Infinite);
            }

            try { startRead(Complete); }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.AdIdReadFailedToStart(ex));
                Complete(null);
            }
        }

        // Pause, background, flush, shutdown and a consent drop below Full.
        internal void ReleaseWithoutAdId() => Complete(null);

        internal void Drop()
        {
            lock (_gate)
            {
                _done = true;
                _deadline?.Dispose();
                _deadline = null;
            }
        }

        // Sends under the lock, so a Drop or release on another thread waits for a send already
        // under way: Shutdown then sees the event before session_end, and Reset and EraseAndStop
        // purge it instead of racing it. Callers hold no other lock, so this cannot deadlock.
        private void Complete(AdIdReading? reading)
        {
            lock (_gate)
            {
                if (_done) return;
                _done = true;
                _deadline?.Dispose();
                _deadline = null;

                var properties = new Dictionary<string, object>(_properties);
                reading?.AddTo(properties);
                try { _send(properties); }
                catch (Exception ex) { Log.Warn(AudienceLogs.HeldLaunchSendThrew(ex)); }
            }
        }
    }
}
