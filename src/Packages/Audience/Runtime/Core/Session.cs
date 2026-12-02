#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;

namespace Immutable.Audience
{
    // Fires a session event (session_start / session_heartbeat / session_end)
    // through ImmutableAudience.TrackFromSession. Declared as a named delegate so
    // Session can be driven by tests with a mock without touching the static SDK surface.
    // timestampOverride backdates the wire eventTimestamp; null means "now".
    internal delegate void TrackDelegate(string eventName, Dictionary<string, object> properties, string sessionId, DateTime? timestampOverride = null);

    // Unity session lifecycle. Emits session_start / session_heartbeat / session_end.
    // duration is engagement time (excludes pause). The heartbeat runs on a
    // background thread; other methods run on the thread that called them. The
    // track callback is invoked with the internal lock released.
    //
    // Start / End / Dispose are not safe to call from multiple threads at once.
    // Callers run them one at a time (ImmutableAudience holds its init lock while
    // calling Init / SetConsent / Shutdown / Reset, the only public entry points
    // that touch a Session). Pause / Resume / OnHeartbeat are safe to call from
    // any thread.
    internal sealed class Session : IDisposable
    {
        internal const int HeartbeatIntervalMs = 60_000;

        // 30s: alt-tab beyond this rolls the session on Resume.
        internal const int PauseTimeoutMs = 30_000;

        private readonly TrackDelegate _track;
        private readonly Func<DateTime> _getUtcNow;
        private readonly int _heartbeatIntervalMs;
        private readonly object _lock = new object();

        private Timer? _heartbeatTimer;
        private string? _sessionId;
        private DateTime _sessionStart;
        private DateTime? _pausedAt;
        // Subtracted from wall-clock so duration reflects engagement.
        private TimeSpan _accumulatedPause;
        private bool _disposed;

        // Current session ID. Null before Start() is called and after End()/Dispose().
        internal string? SessionId
        {
            get { lock (_lock) return _sessionId; }
        }

        // track: fires session events. getUtcNow/heartbeatIntervalMs: test seams.
        internal Session(
            TrackDelegate track,
            Func<DateTime>? getUtcNow = null,
            int heartbeatIntervalMs = HeartbeatIntervalMs)
        {
            _track = track ?? throw new ArgumentNullException(nameof(track));
            _getUtcNow = getUtcNow ?? (() => DateTime.UtcNow);
            _heartbeatIntervalMs = heartbeatIntervalMs;
        }

        // Starts a session. Fires session_start and arms the heartbeat timer.
        internal void Start()
        {
            // Phase 1: shut down the old timer with the internal lock released
            // (the callback takes that lock itself). Old state left intact so a
            // trailing callback sends a heartbeat for the old session, and the
            // backend receives it before the new session_start.
            Timer? oldTimer;
            lock (_lock)
            {
                if (_disposed) return;
                oldTimer = _heartbeatTimer;
                if (oldTimer != null)
                {
                    oldTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    _heartbeatTimer = null;
                }
            }

            // 500ms budget. Double-Start is a misuse path.
            TimerDisposal.DisposeAndWait(oldTimer, TimeSpan.FromMilliseconds(500));

            // Phase 2: populate new state. Re-check _disposed (may have flipped during drain).
            string sessionId;
            lock (_lock)
            {
                if (_disposed) return;

                _sessionId = Guid.NewGuid().ToString();
                _sessionStart = _getUtcNow();
                _pausedAt = null;
                _accumulatedPause = TimeSpan.Zero;

                sessionId = _sessionId;
                _heartbeatTimer = new Timer(_ => OnHeartbeat(), null, _heartbeatIntervalMs, _heartbeatIntervalMs);
            }

            SafeTrack(BuiltInEvents.SessionStart, new Dictionary<string, object>
            {
                ["session_id"] = sessionId
            }, sessionId);
        }

        // Pause on focus-loss. Quiesces heartbeat; 30s threshold evaluated on next Resume.
        internal void Pause()
        {
            lock (_lock)
            {
                if (_disposed || _sessionId == null) return;
                // Keep the original anchor. Shifting forward shrinks Resume's
                // pauseDuration (and ComputeEngagedSecondsLocked's live pause
                // when End fires while paused), over-crediting engagement.
                if (_pausedAt.HasValue)
                {
                    Log.Debug(AudienceLogs.SessionPauseAlreadyPaused);
                    return;
                }
                _pausedAt = _getUtcNow();
            }
        }

        // Resume on focus-gain. Pause >30s rolls the session (End + Start).
        internal void Resume()
        {
            bool extended;
            DateTime pausedAt;
            lock (_lock)
            {
                if (_disposed || _sessionId == null || _pausedAt == null) return;

                pausedAt = _pausedAt.Value;
                var pauseDuration = _getUtcNow() - pausedAt;
                _pausedAt = null;

                // Clamp: wall-clock rewind (NTP) would otherwise over-credit engagement.
                if (pauseDuration < TimeSpan.Zero) pauseDuration = TimeSpan.Zero;

                extended = pauseDuration.TotalMilliseconds > PauseTimeoutMs;

                // Credit in both paths. End (and then Start) reset the accumulator
                // on the extended-pause rollover so there is no double-count.
                _accumulatedPause += pauseDuration;
            }

            if (extended)
            {
                // Extended pause: roll the session. End/Start fire _track outside _lock.
                // Between End and Start other public methods early-return on _sessionId=null.
                // pausedAt: Resume can run long after backgrounding actually began.
                // This corrects the pause that triggers rollover; it does not
                // adjust for earlier short (<=30s) pauses this session, so
                // duration_sec remains the only field with zero pause skew.
                End(pausedAt);
                Start();
            }
        }

        // Ends the session. Drains heartbeat before emitting session_end so wire
        // order holds (drain timeout is best-effort; logs a warning on timeout).
        // endedAt backdates the event timestamp; pass null to fall back to
        // _pausedAt (if the session is currently paused, e.g. Dispose while
        // backgrounded) or current time.
        internal void End(DateTime? endedAt = null)
        {
            // Phase 1: drain outside _lock (OnHeartbeat re-enters _lock).
            DrainHeartbeatTimer();

            // Phase 2: capture fields and reset so subsequent Start/Dispose sees clean state.
            string sessionId;
            long duration;
            DateTime? effectiveEndedAt;
            lock (_lock)
            {
                if (_sessionId == null) return;
                sessionId = _sessionId!;

                // ComputeEngagedSecondsLocked folds in the live pause.
                duration = ComputeEngagedSecondsLocked();
                // Read _pausedAt before ResetSessionStateLocked clears it.
                effectiveEndedAt = endedAt ?? _pausedAt;
                ResetSessionStateLocked();
            }

            // duration is engagement-aware (excludes pause). Web SDK emits
            // wall-clock; dashboards should not assume parity.
            SafeTrack(BuiltInEvents.SessionEnd, new Dictionary<string, object>
            {
                ["session_id"] = sessionId,
                ["duration_sec"] = duration
            }, sessionId, effectiveEndedAt);
        }

        // Emits session_end and seals the session without draining the heartbeat
        // timer. Use when the caller needs to fire session_end inside a short
        // gating lock (e.g. ImmutableAudience.Shutdown under _initLock while
        // _initialized is still true) and will drain + dispose the timer after
        // releasing the lock. Idempotent: a subsequent Dispose() → End() will
        // find _sessionId null and no-op the re-emission.
        internal void EmitEndAndSeal()
        {
            string sessionId;
            long duration;
            DateTime? endedAt;
            lock (_lock)
            {
                if (_disposed || _sessionId == null) return;
                sessionId = _sessionId!;
                duration = ComputeEngagedSecondsLocked();
                // Backdate to _pausedAt if Shutdown fires while backgrounded,
                // same as End()'s extended-pause path.
                endedAt = _pausedAt;
                ResetSessionStateLocked();
            }

            // sessionId is the captured local, not the live SessionId property
            // (already null here via ResetSessionStateLocked): the envelope must
            // carry the ending session's id, not the post-reset null.
            SafeTrack(BuiltInEvents.SessionEnd, new Dictionary<string, object>
            {
                ["session_id"] = sessionId,
                ["duration_sec"] = duration
            }, sessionId, endedAt);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
            }

            // End does the drain + emit. Dispose adds the _disposed latch
            // which blocks subsequent Start/Pause/Resume.
            End();
        }

        // -----------------------------------------------------------------
        // Private
        // -----------------------------------------------------------------

        // Fires a heartbeat. Internal so tests can drive without waiting 60s.
        // Skips while paused so backgrounded games don't dribble heartbeats.
        internal void OnHeartbeat()
        {
            string sessionId;
            long duration;
            lock (_lock)
            {
                if (_disposed || _sessionId == null) return;
                // A paused session doesn't send heartbeats. The timer keeps
                // firing internally; this check stops the event from going out.
                if (_pausedAt.HasValue) return;
                sessionId = _sessionId!;

                duration = ComputeEngagedSecondsLocked();
            }

            // Build outside _lock so track doesn't re-enter.
            var properties = new Dictionary<string, object>
            {
                ["session_id"] = sessionId,
                ["duration_sec"] = duration
            };

            SafeTrack(BuiltInEvents.SessionHeartbeat, properties, sessionId);
        }

        // Stops exceptions from the track callback from reaching upstream.
        // Heartbeat runs on a background timer, where an uncaught exception
        // crashes the game on modern .NET. Start / End run on the caller's
        // thread, where it would bubble into Init / Shutdown.
        private void SafeTrack(string eventName, Dictionary<string, object> properties, string sessionId, DateTime? timestampOverride = null)
        {
            try
            {
                _track(eventName, properties, sessionId, timestampOverride);
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.SessionTrackCallbackThrew(eventName, ex));
            }
        }

        // Stops the timer and waits for the in-flight callback. Runs outside
        // _lock (OnHeartbeat re-enters). 1s budget (quits must not hang). Warns on timeout.
        private void DrainHeartbeatTimer()
        {
            Timer? timer;
            lock (_lock)
            {
                timer = _heartbeatTimer;
                _heartbeatTimer = null;
            }
            if (timer == null) return;

            if (!TimerDisposal.DisposeAndWait(timer, TimeSpan.FromSeconds(1)))
            {
                Log.Warn(AudienceLogs.SessionHeartbeatTimeout);
            }
        }

        // Caller must hold _lock. Engagement seconds = wall-clock − accumulated − live pause.
        // Rounded to match Web SDK's Math.round. Clamped ≥0 for clock rewinds.
        private long ComputeEngagedSecondsLocked()
        {
            var now = _getUtcNow();
            var livePause = _pausedAt.HasValue ? now - _pausedAt.Value : TimeSpan.Zero;
            // Clamp: mirrors the Resume() guard. If the clock rewinds while the
            // session is still paused and End / EmitEndAndSeal fires (e.g.
            // Shutdown while backgrounded), livePause would be negative and,
            // being subtracted, would inflate engagedSeconds past the wall-clock
            // window. The final ≥0 clamp catches negatives but not inflation.
            if (livePause < TimeSpan.Zero) livePause = TimeSpan.Zero;
            var engagedSeconds = ((now - _sessionStart) - _accumulatedPause - livePause).TotalSeconds;
            if (engagedSeconds < 0) return 0;
            return (long)Math.Round(engagedSeconds, MidpointRounding.AwayFromZero);
        }

        // Caller must hold _lock. Clears per-session state after End.
        // Start inlines equivalent assignments; new state fields must update both.
        private void ResetSessionStateLocked()
        {
            _sessionId = null;
            _pausedAt = null;
            _accumulatedPause = TimeSpan.Zero;
        }
    }
}
