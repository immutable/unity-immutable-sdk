#nullable enable

using System;
using System.IO;

namespace Immutable.Audience
{
    // The ids the Unity layer caches for the next launch. Deleted at consent None.
    internal static class CachedAdIds
    {
        // install_referrer_sent stays: deleting it would send install_referrer_received
        // again after the next consent.
        internal static void Delete(string persistentDataPath)
        {
            TryDelete(AudiencePaths.GAIDFile(persistentDataPath));
            TryDelete(AudiencePaths.InstallReferrerFile(persistentDataPath));
            TryDelete(AudiencePaths.AttStatusFile(persistentDataPath));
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
