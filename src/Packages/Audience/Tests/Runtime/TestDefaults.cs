using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    internal static class TestDefaults
    {
        internal const int FlushIntervalSeconds = 600;
        internal const int FlushSize = 1000;

        private static readonly ConcurrentDictionary<string, FileStream> Held =
            new ConcurrentDictionary<string, FileStream>();

        private static bool OnWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        // Makes the file impossible to delete. Windows: an open handle that does not share deletes, as a
        // virus scanner or another process holds one. Elsewhere: a read-only file in a read-only folder
        // (does nothing for a root user). alsoBlockRead holds the file exclusively, so reading it fails too.
        // Undo with AllowDelete.
        internal static void BlockDelete(string file, bool alsoBlockRead = false)
        {
            if (OnWindows || alsoBlockRead)
            {
                Held[file] = alsoBlockRead
                    ? new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            if (OnWindows) return;

            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.ReadOnly);
        }

        // Lets files be created in the folder again after BlockDelete. The file stays blocked.
        // Windows never stops new files, so there is nothing to undo there.
        internal static void AllowNewFiles(string file)
        {
            if (OnWindows) return;

            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.ReadOnly);
        }

        // For tests that use BlockDelete: a root user on Unix can delete anything, so there is nothing to test.
        // Windows always can block a delete.
        internal static void IgnoreUnlessDeleteCanBeBlocked()
        {
            if (OnWindows) return;

            var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var file = Path.Combine(dir, "probe");
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, "x");
            var blocked = false;
            try
            {
                BlockDelete(file);
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { blocked = true; }
            }
            finally
            {
                File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.ReadOnly);
                if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
            }
            if (!blocked) Assert.Ignore("a delete cannot be blocked here (running as root?)");
        }

        internal static void AllowDelete(string file)
        {
            if (Held.TryRemove(file, out var handle)) handle.Dispose();
            if (OnWindows) return;

            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.ReadOnly);
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }
}
