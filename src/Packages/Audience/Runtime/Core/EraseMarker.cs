#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Immutable.Audience
{
    // The files a delete could not remove, saved so they are never sent or reused and are deleted again later.
    // One entry per line: "identity", "queue:<file name>", "adid:<file name>", "sent:<file name>",
    // "synced:<file name>" or "unknown".
    // sent: is an event file that was delivered and could not be deleted afterwards. synced: is the same for a
    // consent sync file. Neither is an erase, so neither is reported as an erase failure. unknown never covers
    // consent sync files: a pending opt-out must still reach the backend.
    internal sealed class EraseMarker
    {
        private const string IdentityLine = "identity";
        private const string UnknownLine = "unknown";
        private const string QueuePrefix = "queue:";
        private const string AdIdPrefix = "adid:";
        private const string SentPrefix = "sent:";
        private const string SyncedPrefix = "synced:";

        // Held for a whole read or write, and never while calling out.
        private static readonly object Gate = new object();

        // The list as it should be when the last save failed, per data folder. Without it a folder that
        // cannot be written would let this run send or read the files the list was meant to hide.
        // Dropped by the next save that works.
        private static readonly Dictionary<string, EraseMarker> Unsaved =
            new Dictionary<string, EraseMarker>(StringComparer.Ordinal);

        internal bool Identity;

        // The marker cannot be trusted (unreadable, corrupt) or a folder could not be listed: any file may be a survivor.
        internal bool Unknown;

        internal readonly HashSet<string> QueueFiles = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> AdIdFiles = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> SentFiles = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> SyncedFiles = new HashSet<string>(StringComparer.Ordinal);

        // Something an erase left behind. SentFiles and SyncedFiles do not count.
        internal bool HasEraseEntries => Identity || Unknown || QueueFiles.Count > 0 || AdIdFiles.Count > 0;

        internal bool IsEmpty => !HasEraseEntries && SentFiles.Count == 0 && SyncedFiles.Count == 0;

        // True for a queue file that must not be read or sent.
        internal bool HidesQueueFile(string name) =>
            Unknown || QueueFiles.Contains(name) || SentFiles.Contains(name);

        // Null when there is no marker and no list waiting to be saved.
        internal static EraseMarker? Load(string persistentDataPath)
        {
            lock (Gate) return ReadWithUnsaved(persistentDataPath);
        }

        // Writes the marker, or deletes it when nothing is left. False when the disk refused.
        internal static bool Save(string persistentDataPath, EraseMarker marker)
        {
            lock (Gate) return Write(persistentDataPath, marker);
        }

        // Ends a retry: drops the entries it handled and adds what it could not delete, in one step. Entries another
        // thread added since the retry read the list stay. False when the disk refused.
        internal static bool Resolve(string persistentDataPath, EraseMarker handled, EraseMarker survivors)
        {
            lock (Gate)
            {
                var marker = ReadWithUnsaved(persistentDataPath) ?? new EraseMarker();
                marker.RemoveHandled(handled);
                marker.MergeFrom(survivors);
                return Write(persistentDataPath, marker);
            }
        }

        // Like Save, but consent files the backend was done with stay listed: an erase leaves the consent
        // sync folder alone, so it must not forget which of its files were already sent.
        internal static bool SaveKeepingSynced(string persistentDataPath, EraseMarker marker)
        {
            lock (Gate)
            {
                var merged = new EraseMarker();
                merged.MergeFrom(marker);
                var current = ReadWithUnsaved(persistentDataPath);
                if (current != null) merged.SyncedFiles.UnionWith(current.SyncedFiles);
                return Write(persistentDataPath, merged);
            }
        }

        // Adds files that could not be deleted. Other entries stay. False when the disk refused.
        internal static bool Add(string persistentDataPath, EraseMarker additions)
        {
            lock (Gate)
            {
                var marker = ReadWithUnsaved(persistentDataPath) ?? new EraseMarker();
                marker.MergeFrom(additions);
                return Write(persistentDataPath, marker);
            }
        }

        // A new process has no in-memory copy of a list that could not be saved.
        internal static void ForgetUnsavedForTests(string persistentDataPath)
        {
            lock (Gate) Unsaved.Remove(persistentDataPath);
        }

        // The identity file was overwritten with new ids, so it no longer holds erased ones.
        internal static void ClearIdentity(string persistentDataPath)
        {
            lock (Gate)
            {
                var marker = ReadWithUnsaved(persistentDataPath);
                if (marker == null || !marker.Identity) return;

                marker.Identity = false;
                Write(persistentDataPath, marker);
            }
        }

        // For the error message, e.g. "the identity file, queued event files". Delivered files are no erase failure.
        internal string Describe()
        {
            var parts = new List<string>();
            if (Identity) parts.Add("the identity file");
            if (AdIdFiles.Count > 0) parts.Add("cached advertising ID files");
            if (QueueFiles.Count > 0) parts.Add("queued event files");
            if (Unknown) parts.Add("files in a folder that could not be listed");
            return string.Join(", ", parts);
        }

        private static EraseMarker? ReadWithUnsaved(string persistentDataPath)
        {
            var marker = Read(persistentDataPath);
            if (!Unsaved.TryGetValue(persistentDataPath, out var unsaved)) return marker;

            marker ??= new EraseMarker();
            marker.MergeFrom(unsaved);
            return marker;
        }

        private void MergeFrom(EraseMarker other)
        {
            Identity |= other.Identity;
            Unknown |= other.Unknown;
            QueueFiles.UnionWith(other.QueueFiles);
            AdIdFiles.UnionWith(other.AdIdFiles);
            SentFiles.UnionWith(other.SentFiles);
            SyncedFiles.UnionWith(other.SyncedFiles);
        }

        private void RemoveHandled(EraseMarker handled)
        {
            if (handled.Identity) Identity = false;
            if (handled.Unknown) Unknown = false;
            QueueFiles.ExceptWith(handled.QueueFiles);
            AdIdFiles.ExceptWith(handled.AdIdFiles);
            SentFiles.ExceptWith(handled.SentFiles);
            SyncedFiles.ExceptWith(handled.SyncedFiles);
        }

        private static EraseMarker? Read(string persistentDataPath)
        {
            var path = AudiencePaths.ErasePendingFile(persistentDataPath);
            var marker = new EraseMarker();
            string[] lines;
            try
            {
                if (!File.Exists(path))
                {
                    if (!Directory.Exists(path)) return null;
                    marker.Unknown = true;
                    return marker;
                }
                lines = File.ReadAllLines(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.ErasePendingReadFailed(ex));
                marker.Unknown = true;
                return marker;
            }

            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (!marker.Add(line)) marker.Unknown = true;
            }

            // A marker is never saved empty, so one that lists nothing was cut short.
            if (marker.IsEmpty) marker.Unknown = true;
            return marker;
        }

        // False for a line that is not an entry. The names become paths, so they must not leave their folder.
        private bool Add(string line)
        {
            if (line == IdentityLine) { Identity = true; return true; }
            if (line == UnknownLine) { Unknown = true; return true; }

            if (line.StartsWith(QueuePrefix, StringComparison.Ordinal))
                return TryAddFile(line.Substring(QueuePrefix.Length), QueueFiles, ".json", ".json.tmp");

            if (line.StartsWith(SentPrefix, StringComparison.Ordinal))
                return TryAddFile(line.Substring(SentPrefix.Length), SentFiles, ".json", ".json.tmp");

            if (line.StartsWith(SyncedPrefix, StringComparison.Ordinal))
                return TryAddFile(line.Substring(SyncedPrefix.Length), SyncedFiles, ".json", ".tmp");

            if (line.StartsWith(AdIdPrefix, StringComparison.Ordinal))
            {
                var name = line.Substring(AdIdPrefix.Length);
                if (!CachedAdIds.IsCachedFileName(name)) return false;
                AdIdFiles.Add(name);
                return true;
            }

            return false;
        }

        private static bool TryAddFile(string name, HashSet<string> into, string suffix, string otherSuffix)
        {
            if (!IsFileName(name) || !(name.EndsWith(suffix, StringComparison.Ordinal)
                                       || name.EndsWith(otherSuffix, StringComparison.Ordinal)))
                return false;
            into.Add(name);
            return true;
        }

        private static bool IsFileName(string name) =>
            name.Length > 0
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && name.IndexOfAny(new[] { '/', '\\' }) < 0
            && name != "." && name != "..";

        private static bool Write(string persistentDataPath, EraseMarker marker)
        {
            var saved = TryWrite(persistentDataPath, marker);
            if (saved || marker.IsEmpty)
            {
                Unsaved.Remove(persistentDataPath);
            }
            else
            {
                var copy = new EraseMarker();
                copy.MergeFrom(marker);
                Unsaved[persistentDataPath] = copy;
            }
            return saved;
        }

        private static bool TryWrite(string persistentDataPath, EraseMarker marker)
        {
            var path = AudiencePaths.ErasePendingFile(persistentDataPath);
            var tmpPath = path + ".tmp";
            try
            {
                if (marker.IsEmpty)
                {
                    File.Delete(path);
                    File.Delete(tmpPath);
                    return true;
                }

                var text = new StringBuilder();
                if (marker.Identity) text.Append(IdentityLine).Append('\n');
                if (marker.Unknown) text.Append(UnknownLine).Append('\n');
                foreach (var name in marker.QueueFiles) text.Append(QueuePrefix).Append(name).Append('\n');
                foreach (var name in marker.AdIdFiles) text.Append(AdIdPrefix).Append(name).Append('\n');
                foreach (var name in marker.SentFiles) text.Append(SentPrefix).Append(name).Append('\n');
                foreach (var name in marker.SyncedFiles) text.Append(SyncedPrefix).Append(name).Append('\n');

                Directory.CreateDirectory(AudiencePaths.AudienceDir(persistentDataPath));
                File.WriteAllText(tmpPath, text.ToString());
                if (File.Exists(path))
                    File.Replace(tmpPath, path, null); // atomic overwrite; no window where the file is absent
                else
                    File.Move(tmpPath, path);
                return true;
            }
            catch (DirectoryNotFoundException) when (marker.IsEmpty)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.ErasePendingWriteFailed(ex));
                return false;
            }
        }
    }
}
