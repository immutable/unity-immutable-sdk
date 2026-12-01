#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Immutable.Audience.Editor
{
    internal readonly struct ScriptFile
    {
        internal ScriptFile(string assetPath, string diskPath)
        {
            AssetPath = assetPath;
            DiskPath = diskPath;
        }

        internal string AssetPath { get; }
        internal string DiskPath { get; }
    }

    internal static class ProjectScripts
    {
        private const long MaxScriptBytes = 1_000_000;
        private const string OwnPackageName = "com.immutable.audience";

        /// <summary>
        /// Lists the scripts on the main thread, then reads and scans them on a background one,
        /// so a big project does not freeze the Editor.
        /// </summary>
        internal static Task<ProjectScanResult> ScanAsync()
        {
            var files = List();
            return Task.Run(() => ProjectScanner.Scan(ReadText(files)));
        }

        // Main thread only: it asks the Asset Database and the Package Manager.
        internal static List<ScriptFile> List()
        {
            var files = new List<ScriptFile>();
            foreach (var guid in AssetDatabase.FindAssets("t:MonoScript", Roots()))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    files.Add(new ScriptFile(path, ToDiskPath(path)));
            }

            return files;
        }

        // The asset path of the first listed script with this file name, or null. Names compare without case.
        internal static string? FindByFileName(IEnumerable<ScriptFile> files, string fileName)
        {
            foreach (var file in files)
            {
                if (string.Equals(Path.GetFileName(file.AssetPath), fileName, StringComparison.OrdinalIgnoreCase))
                    return file.AssetPath;
            }

            return null;
        }

        // Plain file reading, safe on any thread. Unreadable or oversized files are skipped.
        internal static IEnumerable<KeyValuePair<string, string>> ReadText(IEnumerable<ScriptFile> files)
        {
            foreach (var file in files)
            {
                string text;
                try
                {
                    if (new FileInfo(file.DiskPath).Length > MaxScriptBytes) continue;
                    text = File.ReadAllText(file.DiskPath);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                yield return new KeyValuePair<string, string>(file.AssetPath, text);
            }
        }

        // Main thread only. An asset path is relative to the project, and a local package's is not a path on disk.
        internal static string ToDiskPath(string assetPath)
        {
            if (assetPath.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = PackageInfo.FindForAssetPath(assetPath);
                if (package != null)
                    return Path.Combine(package.resolvedPath, assetPath.Substring(package.assetPath.Length).TrimStart('/'));
            }

            return Path.Combine(Path.GetDirectoryName(Application.dataPath)!, assetPath);
        }

        // Assets plus the packages a studio keeps its own code in: embedded, local and git. Registry and built-in
        // packages are Unity's and vendors', thousands of scripts that never hold a studio's Init. This package is
        // skipped because its own tests and samples call Init, so it would always look like a hit.
        private static string[] Roots()
        {
            var roots = new List<string> { "Assets" };
            foreach (var package in PackageInfo.GetAllRegisteredPackages())
            {
                if (package.name == OwnPackageName) continue;
                if (package.source != PackageSource.Embedded
                    && package.source != PackageSource.Local
                    && package.source != PackageSource.Git)
                    continue;
                roots.Add(package.assetPath);
            }

            return roots.ToArray();
        }
    }
}
