#nullable enable

using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Immutable.Audience.Editor
{
    // Opens the wizard once per project on each machine when there is no Init call yet.
    // The flag is a per-user Editor preference, not a project file.
    [InitializeOnLoad]
    internal static class InstallWizardAutoOpen
    {
        private const string KeyPrefix = "Immutable.Audience.InstallWizardAutoOpen.";

        static InstallWizardAutoOpen()
        {
            EditorApplication.delayCall += Start;
        }

        private static void Start()
        {
            // Startup code runs before import finishes, so wait until the Asset Database is ready.
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorApplication.delayCall += Start;
                return;
            }

            var key = KeyPrefix + PlayerSettings.productGUID;
            if (!AutoOpenRules.ShouldCheck(
                    Application.isBatchMode,
                    EditorApplication.isPlayingOrWillChangePlaymode,
                    EditorPrefs.GetBool(key, false)))
                return;

            var scan = ProjectScripts.ScanAsync();
            EditorApplication.update += WaitForScan;

            void WaitForScan()
            {
                if (!scan.IsCompleted) return;
                EditorApplication.update -= WaitForScan;

                // A failed scan leaves the flag unset, so the next Editor start tries again.
                if (scan.IsFaulted || EditorApplication.isPlayingOrWillChangePlaymode) return;

                EditorPrefs.SetBool(key, true);
                if (AutoOpenRules.ShouldOpen(scan.Result.FoundInit)) InstallWizardWindow.Open();
            }
        }
    }
}
