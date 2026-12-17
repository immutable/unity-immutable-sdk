using System.IO;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class ConsentStoreTests
    {
        private string _testDir;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        [Test]
        public void Load_NoFile_ReturnsNull()
        {
            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void SaveThenLoad_RoundtripsValue([Values] ConsentLevel level)
        {
            ConsentStore.Save(_testDir, level);
            Assert.AreEqual(level, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Save_OverwritesPreviousValue()
        {
            ConsentStore.Save(_testDir, ConsentLevel.Anonymous);
            ConsentStore.Save(_testDir, ConsentLevel.Full);

            Assert.AreEqual(ConsentLevel.Full, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Load_MalformedFile_ReturnsNull()
        {
            // A garbage value that isn't a valid enum int.
            var dir = AudiencePaths.AudienceDir(_testDir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(AudiencePaths.ConsentFile(_testDir), "not-an-int");

            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void Load_OutOfRangeIntInFile_ReturnsNull()
        {
            // 999 is parseable as int but not a defined ConsentLevel.
            var dir = AudiencePaths.AudienceDir(_testDir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(AudiencePaths.ConsentFile(_testDir), "999");

            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void Save_OverExistingFile_LeavesTheNewValueAndNoTmp()
        {
            ConsentStore.Save(_testDir, ConsentLevel.Full);
            ConsentStore.Save(_testDir, ConsentLevel.None);

            Assert.AreEqual("0", File.ReadAllText(AudiencePaths.ConsentFile(_testDir)));
            Assert.IsFalse(File.Exists(TmpFile()), "the replace must consume the .tmp");
            Assert.AreEqual(ConsentLevel.None, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Save_ReplacesAStaleTmp()
        {
            ConsentStore.Save(_testDir, ConsentLevel.Anonymous);
            WriteTmp("2");

            ConsentStore.Save(_testDir, ConsentLevel.None);

            Assert.IsFalse(File.Exists(TmpFile()));
            Assert.AreEqual(ConsentLevel.None, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Load_WholeTmpAndNoMainFile_UsesTheTmp([Values] ConsentLevel level)
        {
            WriteTmp(((int)level).ToString());

            Assert.AreEqual(level, ConsentStore.Load(_testDir));
        }

        [TestCase("2", "1", ConsentLevel.Anonymous)]
        [TestCase("2", "0", ConsentLevel.None)]
        [TestCase("1", "0\n", ConsentLevel.None)]
        [TestCase("0", "2", ConsentLevel.Full)]
        public void Load_WholeTmp_BeatsTheMainFile(string main, string tmp, ConsentLevel expected)
        {
            WriteMain(main);
            WriteTmp(tmp);

            Assert.AreEqual(expected, ConsentStore.Load(_testDir));
        }

        [TestCase("")]
        [TestCase("   ")]
        [TestCase("x")]
        [TestCase("7")]
        [TestCase("-1")]
        [TestCase("12")]
        public void Load_TornTmp_IsIgnoredAndTheMainFileIsUsed(string tmp)
        {
            WriteMain("2");
            WriteTmp(tmp);

            Assert.AreEqual(ConsentLevel.Full, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Load_TornTmpAndNoMainFile_ReturnsNull()
        {
            WriteTmp("x");

            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void Load_TmpAndMainBothMissing_ReturnsNull()
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));

            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void RemoveUnfinishedWrite_DeletesOnlyTheTmp()
        {
            WriteMain("1");
            WriteTmp("2");

            ConsentStore.RemoveUnfinishedWrite(_testDir);

            Assert.IsFalse(File.Exists(TmpFile()));
            Assert.AreEqual(ConsentLevel.Anonymous, ConsentStore.Load(_testDir));
        }

        [Test]
        public void Clear_DeletesTheMainFileAndTheTmp()
        {
            WriteMain("1");
            WriteTmp("2");

            ConsentStore.Clear(_testDir);

            Assert.IsFalse(File.Exists(AudiencePaths.ConsentFile(_testDir)));
            Assert.IsFalse(File.Exists(TmpFile()));
            Assert.IsNull(ConsentStore.Load(_testDir));
        }

        [Test]
        public void RemoveUnfinishedWriteAndClear_WithNothingOnDisk_DoNotThrow()
        {
            Assert.DoesNotThrow(() => ConsentStore.RemoveUnfinishedWrite(_testDir), "no folder yet");
            Assert.DoesNotThrow(() => ConsentStore.Clear(_testDir), "no folder yet");

            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            Assert.DoesNotThrow(() => ConsentStore.RemoveUnfinishedWrite(_testDir));
            Assert.DoesNotThrow(() => ConsentStore.Clear(_testDir));
        }

        [Test]
        public void TryOverwrite_ExistingFile_WritesTheLevelInPlaceAndLeavesNoTmp()
        {
            WriteMain("2");

            Assert.IsTrue(ConsentStore.TryOverwrite(_testDir, ConsentLevel.None));

            Assert.AreEqual("0", File.ReadAllText(AudiencePaths.ConsentFile(_testDir)));
            Assert.IsFalse(File.Exists(TmpFile()));
            Assert.AreEqual(ConsentLevel.None, ConsentStore.Load(_testDir));
        }

        [Test]
        public void TryOverwrite_NoFile_ReturnsFalseAndCreatesNothing()
        {
            Assert.IsFalse(ConsentStore.TryOverwrite(_testDir, ConsentLevel.None), "no folder yet");
            Assert.IsFalse(Directory.Exists(AudiencePaths.AudienceDir(_testDir)));

            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            Assert.IsFalse(ConsentStore.TryOverwrite(_testDir, ConsentLevel.None));
            Assert.IsFalse(File.Exists(AudiencePaths.ConsentFile(_testDir)));
        }

#if NET8_0_OR_GREATER
        // Headless build only: relies on .NET enforcing FileShare.None between two opens.
        [Test]
        public void TryOverwrite_FileThatCannotBeWritten_ReturnsFalseAndKeepsTheValue()
        {
            WriteMain("2");

            using (new FileStream(AudiencePaths.ConsentFile(_testDir), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.IsFalse(ConsentStore.TryOverwrite(_testDir, ConsentLevel.None));
            }

            Assert.AreEqual(ConsentLevel.Full, ConsentStore.Load(_testDir));
        }
#endif

        private string TmpFile() => AudiencePaths.ConsentFile(_testDir) + ".tmp";

        private void WriteMain(string text) => WriteFile(AudiencePaths.ConsentFile(_testDir), text);

        private void WriteTmp(string text) => WriteFile(TmpFile(), text);

        private void WriteFile(string path, string text)
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(path, text);
        }
    }
}
