#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Immutable.Audience
{
    // The install referrer the Unity layer caches, and the advertising id file older versions
    // wrote. The advertising id is no longer cached: its file is only ever deleted.
    // They exist only at Full consent: below it nothing is fetched, and leaving Full deletes them.
    internal static class CachedAdIds
    {
        // The fetch workers finish after Init, so one can complete after a downgrade.
        // Delete and the write share this gate and the saved level is read inside it,
        // so whichever runs second sees the other: a late write is skipped, or
        // deleted right after. SetConsent saves the level before it deletes.
        private static readonly object Gate = new object();

        // Called with the level the player moved to, which is below Full. The ATT status
        // is not an advertising id and stays until None. install_referrer_sent stays:
        // deleting it would send install_referrer_received again after the next consent.
        // False when a file could not be deleted (a missing file counts as deleted);
        // survivors, when given, receives the names of those files.
        internal static bool DeleteForLevel(string persistentDataPath, ConsentLevel level, EraseMarker? survivors = null)
        {
            lock (Gate)
            {
                // .tmp: a write that did not finish holds the same value.
                var deleted = TryDelete(AudiencePaths.GAIDFile(persistentDataPath), survivors);
                deleted &= TryDelete(AudiencePaths.GAIDFile(persistentDataPath) + ".tmp", survivors);
                deleted &= TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath), survivors);
                deleted &= TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath) + ".tmp", survivors);
                if (level == ConsentLevel.None)
                    deleted &= TryDelete(AudiencePaths.AttStatusFile(persistentDataPath), survivors);
                return deleted;
            }
        }

        // Deletes the files an erase left behind, by name. A name is only accepted if it is one of ours.
        internal static bool DeleteNamed(string persistentDataPath, IEnumerable<string> names, EraseMarker survivors)
        {
            lock (Gate)
            {
                var deleted = true;
                foreach (var name in names)
                    if (IsCachedFileName(name))
                        deleted &= TryDelete(Path.Combine(AudiencePaths.AudienceDir(persistentDataPath), name), survivors);
                return deleted;
            }
        }

        // True when an erase left this file behind, or the list of such files cannot be trusted. It may hold
        // erased values, so the caller must not read it.
        internal static bool IsHiddenByErase(string persistentDataPath, string fileName)
        {
            var marker = EraseMarker.Load(persistentDataPath);
            return marker != null && (marker.Unknown || marker.AdIdFiles.Contains(fileName));
        }

        internal static bool IsCachedFileName(string name)
        {
            const string probe = "";
            foreach (var path in new[]
            {
                AudiencePaths.GAIDFile(probe), AudiencePaths.InstallReferrerFile(probe), AudiencePaths.AttStatusFile(probe),
            })
            {
                var file = Path.GetFileName(path);
                if (name == file || name == file + ".tmp") return true;
            }
            return false;
        }

        internal static void WriteIfConsented(string persistentDataPath, Action write)
        {
            lock (Gate)
            {
                var saved = ConsentStore.Load(persistentDataPath);
                if (saved.HasValue && !saved.Value.CanIdentify()) return;
                write();
            }
        }

        private static bool TryDelete(string path, EraseMarker? survivors)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.CachedAdIdDeleteFailed(Path.GetFileName(path), ex));
                survivors?.AdIdFiles.Add(Path.GetFileName(path));
                return false;
            }
        }
    }
}
