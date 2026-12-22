#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Immutable.Audience
{
    // Consent changes the backend has not acknowledged yet. Each one is written to
    // imtbl_audience/consent_sync/ before it is sent and deleted only after a 2xx, so an
    // opt-out made offline, or just before the game quits, still arrives at the next
    // launch. One pump sends them oldest first, one at a time, so the backend ends on
    // the player's latest choice.
    //
    // Nothing else in the SDK touches this folder: Reset, SetConsent and the queue purge
    // leave it alone, because a pending None call is what must survive an erase. The one
    // exception is a call the backend is done with whose file could not be deleted: it is
    // listed in the erase marker, never sent again, and deleted by name at a later Init.
    internal sealed class ConsentSyncQueue
    {
        // ConsentSyncFailed fires for a 429 only after this many tries.
        internal const int RateLimitedAttemptsBeforeReport = 4;

        internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

        // From the fourth try on, so a server that keeps answering Retry-After: 0 is not hit in a tight loop.
        internal static readonly TimeSpan LateRetryFloor = TimeSpan.FromSeconds(1);

        private sealed class Entry
        {
            internal readonly string? FilePath; // null when the write failed: sent this run, lost on restart
            internal readonly string Body;
            internal int Attempts;
            internal bool Reported;

            internal Entry(string? filePath, string body)
            {
                FilePath = filePath;
                Body = body;
            }
        }

        private enum Kind { Delivered, Retry, Rejected, Interrupted }

        private readonly struct Outcome
        {
            internal readonly Kind Kind;
            internal readonly int Status; // 0 = no response
            internal readonly TimeSpan? RetryAfter;
            internal readonly string? Error;

            internal Outcome(Kind kind, int status = 0, TimeSpan? retryAfter = null, string? error = null)
            {
                Kind = kind;
                Status = status;
                RetryAfter = retryAfter;
                Error = error;
            }
        }

        // Consent files already warned about in this run, so a stuck one is logged once.
        private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.Ordinal);

        private readonly string _persistentDataPath;
        private readonly string _dir;
        private readonly HttpClient _client;
        private readonly string _url;
        private readonly string _publishableKey;
        private readonly Action<AudienceErrorCode, string> _notify;
        private readonly CancellationToken _ct;
        private readonly Random _random = new Random();

        // Guards everything below, and the disk work that must stay in step with it.
        // Never held across a network call or a delay.
        private readonly object _gate = new object();
        private readonly List<Entry> _pending = new List<Entry>();
        private bool _loaded;
        private bool _running;
        private Task? _pump;
        private long _lastTicks;

        // Set when the folder or a saved call cannot be read: sending waits for the next launch,
        // because anything sent now would reach the backend before the older call that is stuck.
        private bool _stalled;

        // ct is the Shutdown token: once cancelled, the pump stops and every call stays on disk.
        internal ConsentSyncQueue(
            string persistentDataPath,
            HttpClient client,
            string url,
            string publishableKey,
            Action<AudienceErrorCode, string> notify,
            CancellationToken ct)
        {
            _persistentDataPath = persistentDataPath;
            _dir = AudiencePaths.ConsentSyncDir(persistentDataPath);
            _client = client;
            _url = url;
            _publishableKey = publishableKey;
            _notify = notify;
            _ct = ct;
        }

        // Called at Init: a new run, so a stuck file is warned about once more.
        internal static void BeginRun()
        {
            lock (Warned) Warned.Clear();
        }

        // Deletes consent files the backend was done with, by name. The names come from a marker that
        // only accepts bare file names. Failures go back in survivors and are only logged: no erase was asked for.
        internal static void DeleteSynced(string persistentDataPath, IEnumerable<string> names, EraseMarker survivors)
        {
            var dir = AudiencePaths.ConsentSyncDir(persistentDataPath);
            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (TryDelete(path)) continue;
                survivors.SyncedFiles.Add(name);
                WarnNotDeleted(path);
            }
        }

        // Called at Init: sends what an earlier run left behind.
        internal void Resume()
        {
            lock (_gate) StartPumpLocked();
        }

        // Persists the call, then queues it. The write happens before any send.
        internal void Add(string body)
        {
            lock (_gate)
            {
                // Pending files from earlier runs go first, so the order on disk is the order sent.
                LoadLocked();

                string? path = null;
                var ticks = Math.Max(DateTime.UtcNow.Ticks, _lastTicks + 1);
                try
                {
                    path = WriteFile(_dir, body, ticks);
                    _lastTicks = ticks;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn(AudienceLogs.ConsentSyncWriteFailed(ex));
                }

                _pending.Add(new Entry(path, body));
                StartPumpLocked();
            }
        }

        // True when the pump has ended (or never ran) within the timeout.
        internal bool WaitForIdle(TimeSpan timeout)
        {
            Task? pump;
            lock (_gate) pump = _pump;
            if (pump == null) return true;
            try { return pump.Wait(timeout); }
            catch (AggregateException) { return true; }
        }

        // How long to wait after the nth failed try of one call. Retry-After wins, capped
        // at an hour; otherwise 1 s doubling to 5 min, plus or minus 25 percent.
        internal static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter, double jitter)
        {
            TimeSpan delay;
            if (retryAfter.HasValue)
            {
                delay = retryAfter.Value < TimeSpan.Zero ? TimeSpan.Zero : retryAfter.Value;
                if (delay > MaxRetryAfter) delay = MaxRetryAfter;
            }
            else
            {
                var seconds = Math.Min(1L << Math.Min(Math.Max(attempt - 1, 0), 20), (long)MaxBackoff.TotalSeconds);
                var unit = Math.Min(1.0, Math.Max(0.0, jitter));
                delay = TimeSpan.FromSeconds(seconds * (0.75 + 0.5 * unit));
            }

            return attempt >= RateLimitedAttemptsBeforeReport && delay < LateRetryFloor ? LateRetryFloor : delay;
        }

        // Network failures, timeouts, 408, 429 and 5xx can succeed later. Any other
        // non-2xx can never succeed for this body, so the call is dropped.
        internal static bool IsRetryable(int status) =>
            status == 0 || status == 408 || status == 429 || status >= 500;

        private void StartPumpLocked()
        {
            if (_running || _ct.IsCancellationRequested) return;
            _running = true;
            _pump = Task.Run(PumpAsync);
        }

        private async Task PumpAsync()
        {
            try
            {
                while (true)
                {
                    Entry entry;
                    lock (_gate)
                    {
                        LoadLocked();
                        if (_pending.Count == 0 || _stalled || _ct.IsCancellationRequested)
                        {
                            _running = false;
                            return;
                        }
                        entry = _pending[0];
                    }

                    var outcome = await SendOnceAsync(entry).ConfigureAwait(false);
                    switch (outcome.Kind)
                    {
                        case Kind.Delivered:
                            Remove(entry);
                            break;

                        case Kind.Rejected:
                            _notify(AudienceErrorCode.ConsentSyncFailed,
                                $"Consent sync failed with status {outcome.Status}, not retried");
                            Remove(entry);
                            break;

                        case Kind.Retry:
                            if (await BackOffAsync(entry, outcome).ConfigureAwait(false)) break;
                            lock (_gate) _running = false;
                            return;

                        default:
                            // Shutdown cancelled the request: the file stays for the next launch.
                            lock (_gate) _running = false;
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn(AudienceLogs.ConsentSyncPumpFailed(ex));
                lock (_gate) _running = false;
            }
        }

        private async Task<Outcome> SendOnceAsync(Entry entry)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, _url);
                request.Headers.Add(Constants.PublishableKeyHeader, _publishableKey);
                request.Content = new StringContent(entry.Body, Encoding.UTF8, "application/json");
                using var response = await _client.SendAsync(request, _ct).ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status >= 200 && status < 300) return new Outcome(Kind.Delivered, status);
                if (!IsRetryable(status)) return new Outcome(Kind.Rejected, status);
                return new Outcome(Kind.Retry, status, HttpRetry.ParseRetryAfter(response));
            }
            catch (Exception ex)
            {
                // Cancelled or disposed by Shutdown is not a failure. A client timeout throws
                // the same cancellation type with the token still clear, so it falls through.
                if (_ct.IsCancellationRequested) return new Outcome(Kind.Interrupted);
                return new Outcome(Kind.Retry, 0, null, ex.Message);
            }
        }

        // Returns false when Shutdown cancelled the wait.
        private async Task<bool> BackOffAsync(Entry entry, Outcome outcome)
        {
            entry.Attempts++;

            // Once per call, not on every retry. A 429 is expected load shedding, so it is
            // reported only after the fourth try.
            if (!entry.Reported && (outcome.Status != 429 || entry.Attempts >= RateLimitedAttemptsBeforeReport))
            {
                entry.Reported = true;
                _notify(AudienceErrorCode.ConsentSyncFailed, outcome.Status == 0
                    ? $"Consent sync failed, will retry: {outcome.Error}"
                    : $"Consent sync failed with status {outcome.Status}, will retry");
            }

            try
            {
                await Task.Delay(RetryDelay(entry.Attempts, outcome.RetryAfter, _random.NextDouble()), _ct)
                    .ConfigureAwait(false);
                return true;
            }
            catch (Exception) when (_ct.IsCancellationRequested)
            {
                return false;
            }
        }

        // The backend is done with this call, so it leaves the list now and newer calls go out in order.
        // A file that cannot be deleted is listed in the erase marker instead: the next launch would
        // otherwise send it again, ahead of the newer calls. If the list cannot be saved either, nothing
        // would stop that replay after a later opt-out, so the call and everything newer wait for the
        // next launch, which sends them oldest first.
        private void Remove(Entry entry)
        {
            var held = false;
            lock (_gate)
            {
                _pending.Remove(entry);
                if (entry.FilePath == null || TryDelete(entry.FilePath)) return;

                var stuck = new EraseMarker();
                stuck.SyncedFiles.Add(Path.GetFileName(entry.FilePath));
                if (EraseMarker.Add(_persistentDataPath, stuck))
                {
                    WarnNotDeleted(entry.FilePath);
                    return;
                }

                _pending.Insert(0, entry);
                _stalled = true;
                held = true;
            }

            if (held)
                _notify(AudienceErrorCode.ConsentSyncFailed,
                    "Consent sync paused: a sent consent change could not be deleted or recorded, so the rest wait for the next launch");
        }

        private static void WarnNotDeleted(string path)
        {
            lock (Warned)
            {
                if (!Warned.Add(path)) return;
            }
            Log.Warn(AudienceLogs.ConsentSyncFileNotDeleted(Path.GetFileName(path)));
        }

        // Reads the folder once, oldest first. A file that cannot be parsed, or is past the
        // stale window, is deleted. One that cannot be read stops the load and the sending,
        // so the files behind it keep their place for the next launch. A file the erase marker
        // lists as handled is skipped: it was sent already, and only its delete failed.
        private void LoadLocked()
        {
            if (_loaded) return;
            _loaded = true;

            string[] paths;
            try
            {
                if (!Directory.Exists(_dir)) return;
                foreach (var leftover in Directory.GetFiles(_dir, "*.tmp")) TryDelete(leftover);
                paths = Directory.GetFiles(_dir, "*.json");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.ConsentSyncFileUnreadable(_dir, ex));
                _stalled = true;
                return;
            }

            Array.Sort(paths, (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
            var handled = EraseMarker.Load(_persistentDataPath)?.SyncedFiles;
            var staleBefore = DateTime.UtcNow.AddDays(-Constants.StaleEventDays);

            // Before the read loop, which can stop early: new calls must sort after every file here.
            foreach (var path in paths)
                _lastTicks = Math.Max(_lastTicks, TicksOf(path) ?? 0);

            foreach (var path in paths)
            {
                if (handled != null && handled.Contains(Path.GetFileName(path))) continue;

                var ticks = TicksOf(path);
                if (ticks.HasValue)
                {
                    if (new DateTime(ticks.Value, DateTimeKind.Utc) < staleBefore)
                    {
                        TryDelete(path);
                        Log.Warn(AudienceLogs.ConsentSyncFileDropped(path, "older than the stale window"));
                        continue;
                    }
                }

                string text;
                try
                {
                    text = File.ReadAllText(path);
                }
                catch (FileNotFoundException)
                {
                    continue; // already sent and deleted by another run
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn(AudienceLogs.ConsentSyncFileUnreadable(path, ex));
                    _stalled = true;
                    break;
                }

                if (!IsValidBody(text))
                {
                    TryDelete(path);
                    Log.Warn(AudienceLogs.ConsentSyncFileDropped(path, "not a consent call"));
                    continue;
                }

                _pending.Add(new Entry(path, text));
            }
        }

        private static bool IsValidBody(string text)
        {
            try
            {
                return JsonReader.DeserializeObject(text).TryGetValue("status", out var status)
                    && (status is "none" || status is "anonymous" || status is "full");
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Names are {ticks, zero padded}_{guid}.json so an ordinal sort is oldest first.
        private static string WriteFile(string dir, string body, long ticks)
        {
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, $"{ticks:D19}_{Guid.NewGuid():N}.json");
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, body);
                File.Move(tmp, path);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
            return path;
        }

        private static long? TicksOf(string path)
        {
            var name = Path.GetFileName(path);
            var underscore = name.IndexOf('_');
            if (underscore <= 0 || !long.TryParse(name.Substring(0, underscore), out var ticks)) return null;
            return ticks >= 0 && ticks <= DateTime.MaxValue.Ticks ? ticks : (long?)null;
        }

        // False when the file is still there.
        private static bool TryDelete(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
