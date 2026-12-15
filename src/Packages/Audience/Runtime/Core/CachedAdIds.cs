#nullable enable

using System;
using System.IO;

namespace Immutable.Audience
{
    // The ids the Unity layer caches for the next launch. They exist only at Full consent:
    // below it nothing is fetched, and leaving Full deletes them.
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
        internal static void DeleteForLevel(string persistentDataPath, ConsentLevel level)
        {
            lock (Gate)
            {
                // .tmp: a write that did not finish holds the same value.
                TryDelete(AudiencePaths.GAIDFile(persistentDataPath));
                TryDelete(AudiencePaths.GAIDFile(persistentDataPath) + ".tmp");
                TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath));
                TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath) + ".tmp");
                if (level == ConsentLevel.None)
                    TryDelete(AudiencePaths.AttStatusFile(persistentDataPath));
            }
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

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.CachedAdIdDeleteFailed(Path.GetFileName(path), ex));
            }
        }
    }
}
