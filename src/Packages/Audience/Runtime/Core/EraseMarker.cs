#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Immutable.Audience
{
    // The files an erase could not delete, saved so they are never sent or reused and are deleted again later.
    // One entry per line: "identity", "queue:<file name>", "adid:<file name>" or "unknown".
    internal sealed class EraseMarker
    {
        private const string IdentityLine = "identity";
        private const string UnknownLine = "unknown";
        private const string QueuePrefix = "queue:";
        private const string AdIdPrefix = "adid:";

        // Held for a whole read or write, and never while calling out.
        private static readonly object Gate = new object();

        internal bool Identity;

        // The marker cannot be trusted (unreadable, corrupt) or a folder could not be listed: any file may be a survivor.
        internal bool Unknown;

        internal readonly HashSet<string> QueueFiles = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> AdIdFiles = new HashSet<string>(StringComparer.Ordinal);

        internal bool IsEmpty => !Identity && !Unknown && QueueFiles.Count == 0 && AdIdFiles.Count == 0;

        // Null when there is no marker.
        internal static EraseMarker? Load(string persistentDataPath)
        {
            lock (Gate) return Read(persistentDataPath);
        }

        // Writes the marker, or deletes it when nothing is left. False when the disk refused.
        internal static bool Save(string persistentDataPath, EraseMarker marker)
        {
            lock (Gate) return Write(persistentDataPath, marker);
        }

        // The identity file could not be deleted. Other entries stay. False when the disk refused.
        internal static bool AddIdentity(string persistentDataPath)
        {
            lock (Gate)
            {
                var marker = Read(persistentDataPath) ?? new EraseMarker();
                marker.Identity = true;
                return Write(persistentDataPath, marker);
            }
        }

        // The identity file was overwritten with new ids, so it no longer holds erased ones.
        internal static void ClearIdentity(string persistentDataPath)
        {
            lock (Gate)
            {
                var marker = Read(persistentDataPath);
                if (marker == null || !marker.Identity) return;

                marker.Identity = false;
                Write(persistentDataPath, marker);
            }
        }

        // For the error message, e.g. "the identity file, queued event files".
        internal string Describe()
        {
            var parts = new List<string>();
            if (Identity) parts.Add("the identity file");
            if (AdIdFiles.Count > 0) parts.Add("cached advertising ID files");
            if (QueueFiles.Count > 0) parts.Add("queued event files");
            if (Unknown) parts.Add("files in a folder that could not be listed");
            return string.Join(", ", parts);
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
            {
                var name = line.Substring(QueuePrefix.Length);
                if (!IsFileName(name) || !(name.EndsWith(".json", StringComparison.Ordinal)
                                           || name.EndsWith(".json.tmp", StringComparison.Ordinal)))
                    return false;
                QueueFiles.Add(name);
                return true;
            }

            if (line.StartsWith(AdIdPrefix, StringComparison.Ordinal))
            {
                var name = line.Substring(AdIdPrefix.Length);
                if (!CachedAdIds.IsCachedFileName(name)) return false;
                AdIdFiles.Add(name);
                return true;
            }

            return false;
        }

        private static bool IsFileName(string name) =>
            name.Length > 0
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && name.IndexOfAny(new[] { '/', '\\' }) < 0
            && name != "." && name != "..";

        private static bool Write(string persistentDataPath, EraseMarker marker)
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
