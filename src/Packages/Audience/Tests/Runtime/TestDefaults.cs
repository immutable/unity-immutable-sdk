using System;
using System.IO;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    internal static class TestDefaults
    {
        internal const int FlushIntervalSeconds = 600;
        internal const int FlushSize = 1000;

        // Windows refuses to delete a read-only file; Unix refuses to delete inside a read-only directory.
        // Marking both blocks the delete on either. Does nothing for a root user on Unix.
        internal static void BlockDelete(string file)
        {
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.ReadOnly);
        }

        // Lets files be created in the folder again after BlockDelete. The file stays read-only, which
        // still blocks deleting it on Windows. On Unix nothing is checked until something tries to delete it.
        internal static void AllowNewFiles(string file)
        {
            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.ReadOnly);
        }

        // For tests that use BlockDelete: a root user on Unix can delete anything, so there is nothing to test.
        internal static void IgnoreUnlessDeleteCanBeBlocked()
        {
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
            var dir = Path.GetDirectoryName(file);
            File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.ReadOnly);
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }
}
