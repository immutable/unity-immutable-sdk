#nullable enable

using System;
using System.IO;

namespace Immutable.Audience
{
    // The ids the Unity layer caches for the next launch. Deleted at consent None.
    internal static class CachedAdIds
    {
        // The fetch workers finish after Init, so one can complete after a withdrawal.
        // Delete and the write share this gate and the saved level is read inside it,
        // so whichever runs second sees the other: a late write is skipped, or
        // deleted right after. SetConsent saves the level before it deletes.
        private static readonly object Gate = new object();

        // install_referrer_sent stays: deleting it would send install_referrer_received
        // again after the next consent.
        internal static void Delete(string persistentDataPath)
        {
            lock (Gate)
            {
                TryDelete(AudiencePaths.GAIDFile(persistentDataPath));
                TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath));
                TryDelete(AudiencePaths.AttStatusFile(persistentDataPath));
            }
        }

        internal static void WriteIfConsented(string persistentDataPath, Action write)
        {
            lock (Gate)
            {
                if (ConsentStore.Load(persistentDataPath) == ConsentLevel.None) return;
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
