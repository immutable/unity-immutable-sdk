#nullable enable

using System;
using System.IO;

namespace Immutable.Audience
{
    internal enum AppLaunchKind
    {
        None,
        FirstLaunch,
        Updated,
    }

    // Compares the running game version with the one saved on the previous launch.
    internal static class AppVersionTracker
    {
        // The SDK folder means an existing player: older SDK versions created it
        // at Init, even for a player who only ever ran at consent None. Read
        // this before Init creates it.
        internal static bool HadPriorState(string persistentDataPath) =>
            Directory.Exists(AudiencePaths.AudienceDir(persistentDataPath));

        // Saves currentVersion and reports what changed since the last launch.
        // An existing player seen for the first time is recorded without an event.
        internal static (AppLaunchKind kind, string? previousVersion) Observe(
            string persistentDataPath, string? currentVersion, bool hadPriorState)
        {
            if (string.IsNullOrEmpty(currentVersion)) return (AppLaunchKind.None, null);

            var previous = Load(persistentDataPath);
            if (previous == currentVersion) return (AppLaunchKind.None, null);

            Save(persistentDataPath, currentVersion!);

            if (previous != null) return (AppLaunchKind.Updated, previous);
            return (hadPriorState ? AppLaunchKind.None : AppLaunchKind.FirstLaunch, null);
        }

        private static string? Load(string persistentDataPath)
        {
            try
            {
                var path = AudiencePaths.AppVersionFile(persistentDataPath);
                if (!File.Exists(path)) return null;
                var text = File.ReadAllText(path).Trim();
                return text.Length > 0 ? text : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // A failed write means the event may repeat on the next launch, which
        // is better than never sending it.
        private static void Save(string persistentDataPath, string version)
        {
            try
            {
                Directory.CreateDirectory(AudiencePaths.AudienceDir(persistentDataPath));
                var path = AudiencePaths.AppVersionFile(persistentDataPath);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, version);
                try
                {
                    File.Move(tmp, path);
                }
                catch (IOException)
                {
                    File.Delete(path);
                    File.Move(tmp, path);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn(AudienceLogs.AppVersionWriteFailed(ex));
            }
        }
    }
}
