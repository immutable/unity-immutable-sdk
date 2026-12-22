#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Immutable.Audience
{
    // File-per-event persistent store. Each event is written as an atomic
    // {ticks}_{uuid}.json file inside imtbl_audience/queue/.
    internal sealed class DiskStore
    {
        private readonly string _persistentDataPath;
        private readonly string _queueDir;

        internal DiskStore(string persistentDataPath)
        {
            _persistentDataPath = persistentDataPath;
            _queueDir = Path.Combine(persistentDataPath, "imtbl_audience", "queue");
            Directory.CreateDirectory(_queueDir);
        }

        // Atomically writes json as a new event file.
        internal void Write(string json)
        {
            var fileName = $"{DateTime.UtcNow.Ticks}_{Guid.NewGuid():N}.json";
            var finalPath = Path.Combine(_queueDir, fileName);
            var tmpPath = finalPath + ".tmp";

            File.WriteAllText(tmpPath, json);

            try
            {
                File.Move(tmpPath, finalPath);
            }
            catch (IOException)
            {
                File.Delete(finalPath);
                File.Move(tmpPath, finalPath);
            }
        }

        // Returns up to maxSize file paths, oldest first. Files outside the
        // backend's accepted eventTimestamp window (more than StaleEventDays
        // in the past, or more than MaxClockSkewFutureHours in the future --
        // e.g. from a device with a badly-skewed system clock) are deleted
        // and excluded: the backend would reject them anyway. Files a delete could not remove
        // (see EraseMarker) are never returned.
        internal IReadOnlyList<string> ReadBatch(int maxSize)
        {
            if (maxSize <= 0)
                return Array.Empty<string>();

            maxSize = Math.Min(maxSize, Constants.MaxBatchSize);

            var now = DateTime.UtcNow;
            var pastCutoff = now.AddDays(-Constants.StaleEventDays);
            var futureCutoff = now.AddHours(Constants.MaxClockSkewFutureHours);

            var result = new List<string>();

            // Sort by filename (ticks prefix), oldest first.
            // Missing queue dir is empty queue. Matches DeleteAll.
            string[] paths;
            try { paths = Directory.GetFiles(_queueDir, "*.json"); }
            catch (DirectoryNotFoundException) { return Array.Empty<string>(); }

            var erased = EraseMarker.Load(_persistentDataPath);
            if (erased != null && erased.Unknown) return Array.Empty<string>();

            var files = paths.OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal);

            foreach (var path in files)
            {
                if (result.Count >= maxSize)
                    break;

                if (erased != null && erased.HidesQueueFile(Path.GetFileName(path)))
                    continue;

                // Window check: parse ticks from filename prefix
                var name = Path.GetFileNameWithoutExtension(path);
                var underscoreIdx = name.IndexOf('_');
                if (underscoreIdx > 0 && long.TryParse(name.Substring(0, underscoreIdx), out var ticks))
                {
                    var fileTime = new DateTime(ticks, DateTimeKind.Utc);
                    if (fileTime < pastCutoff || fileTime > futureCutoff)
                    {
                        TryDelete(path);
                        continue;
                    }
                }

                result.Add(path);
            }

            return result;
        }

        // Deletes event files after they were sent or dropped. One that cannot be deleted goes in the marker
        // as sent, or ReadBatch returns it again: a flush never finishes and its events are sent twice.
        internal void Delete(IEnumerable<string> paths)
        {
            List<string>? stuck = null;
            foreach (var path in paths)
            {
                if (!TryDelete(path))
                    (stuck ??= new List<string>()).Add(Path.GetFileName(path));
            }

            if (stuck == null) return;
            Log.Warn(AudienceLogs.QueueFinishedDeleteFailed(stuck.Count));
            var left = new EraseMarker();
            left.SentFiles.UnionWith(stuck);
            EraseMarker.Add(_persistentDataPath, left);
        }

        // Number of event files on disk that can still be sent. Reads the filesystem
        // each call so concurrent Write / Delete from any thread is reflected
        // without a separately maintained counter that could drift. Files an earlier erase
        // or a failed delete left behind are not counted: they are never sent.
        internal int Count()
        {
            string[] paths;
            try { paths = Directory.GetFiles(_queueDir, "*.json"); }
            catch (DirectoryNotFoundException) { return 0; }

            var erased = EraseMarker.Load(_persistentDataPath);
            if (erased == null) return paths.Length;
            return paths.Count(p => !erased.HidesQueueFile(Path.GetFileName(p)));
        }

        // True when the file is gone afterwards (a missing file counts).
        private static bool TryDelete(string path)
        {
            try { File.Delete(path); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // True when no event file is left behind. Failures are logged, and the caller decides what to report.
        // survivors, when given, receives the names of the files that are left.
        internal bool DeleteAll(EraseMarker? survivors = null)
        {
            var failed = 0;
            // .json.tmp: a write that did not finish. Never read as an event, but it holds one.
            foreach (var pattern in new[] { "*.json", "*.json.tmp" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(_queueDir, pattern); }
                catch (DirectoryNotFoundException) { continue; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn(AudienceLogs.QueueListFailed(ex));
                    failed++;
                    if (survivors != null) survivors.Unknown = true;
                    continue;
                }

                foreach (var path in paths)
                {
                    if (TryDelete(path)) continue;
                    failed++;
                    survivors?.QueueFiles.Add(Path.GetFileName(path));
                }
            }

            if (failed > 0) Log.Warn(AudienceLogs.QueueDeleteFailed(failed));
            return failed == 0;
        }

        // Deletes the files an erase left behind, by name. The names come from a marker that only
        // accepts bare file names, so none can point outside the queue folder.
        internal bool DeleteNamed(IEnumerable<string> names, EraseMarker survivors)
        {
            var failed = DeleteNamed(names, survivors.QueueFiles);
            if (failed > 0) Log.Warn(AudienceLogs.QueueDeleteFailed(failed));
            return failed == 0;
        }

        // Deletes delivered files an earlier delete could not remove. Failures are only logged: no erase was asked for.
        internal bool DeleteSent(IEnumerable<string> names, EraseMarker survivors)
        {
            var failed = DeleteNamed(names, survivors.SentFiles);
            if (failed > 0) Log.Warn(AudienceLogs.QueueFinishedDeleteFailed(failed));
            return failed == 0;
        }

        private int DeleteNamed(IEnumerable<string> names, HashSet<string> survivors)
        {
            var failed = 0;
            foreach (var name in names)
            {
                if (TryDelete(Path.Combine(_queueDir, name))) continue;
                failed++;
                survivors.Add(name);
            }
            return failed;
        }

    }
}
