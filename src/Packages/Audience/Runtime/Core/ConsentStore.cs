#nullable enable

using System;
using System.IO;

namespace Immutable.Audience
{
    internal static class ConsentStore
    {
        internal static void Save(string persistentDataPath, ConsentLevel level)
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(persistentDataPath));

            var filePath = AudiencePaths.ConsentFile(persistentDataPath);
            var tmpPath = TmpFile(filePath);

            File.WriteAllText(tmpPath, ((int)level).ToString());

            if (File.Exists(filePath))
                File.Replace(tmpPath, filePath, null); // atomic overwrite; no window where the file is absent
            else
                File.Move(tmpPath, filePath);
        }

        // Deletes only the unfinished write, so Load reads the main file again.
        internal static void RemoveUnfinishedWrite(string persistentDataPath) =>
            TryDelete(TmpFile(AudiencePaths.ConsentFile(persistentDataPath)));

        // Writes over the existing file in place. It needs no new disk blocks, so it can work when creating
        // the .tmp does not. Not atomic, so only a fallback.
        internal static bool TryOverwrite(string persistentDataPath, ConsentLevel level)
        {
            try
            {
                var filePath = AudiencePaths.ConsentFile(persistentDataPath);
                if (!File.Exists(filePath)) return false;

                File.WriteAllText(filePath, ((int)level).ToString());
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Deletes the saved level and any unfinished write, so the next launch uses the config default.
        internal static void Clear(string persistentDataPath)
        {
            var filePath = AudiencePaths.ConsentFile(persistentDataPath);
            TryDelete(filePath);
            TryDelete(TmpFile(filePath));
        }

        // Returns null on missing/malformed/unreadable file; caller falls back to config default.
        internal static ConsentLevel? Load(string persistentDataPath)
        {
            var filePath = AudiencePaths.ConsentFile(persistentDataPath);
            // The .tmp is written after the main file and removed by the replace, so a whole one is the newer write.
            return Read(TmpFile(filePath)) ?? Read(filePath);
        }

        private static string TmpFile(string filePath) => filePath + ".tmp";

        private static ConsentLevel? Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                var text = File.ReadAllText(path).Trim();
                // Range check is reflection-free (Enum.IsDefined uses reflection; under
                // Unity 6's tighter IL2CPP stripping the metadata it walks may be
                // stripped even with link.xml preserve="all" on the assembly).
                if (int.TryParse(text, out var raw)
                    && raw >= (int)ConsentLevel.None && raw <= (int)ConsentLevel.Full)
                    return (ConsentLevel)raw;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return null;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
