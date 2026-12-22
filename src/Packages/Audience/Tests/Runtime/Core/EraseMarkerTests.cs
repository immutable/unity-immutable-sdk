using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class EraseMarkerTests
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

        private string MarkerPath => AudiencePaths.ErasePendingFile(_testDir);

        private void WriteMarker(string text)
        {
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(MarkerPath, text);
        }

        [Test]
        public void Load_NoMarker_ReturnsNull()
        {
            Assert.IsNull(EraseMarker.Load(_testDir));
        }

        [Test]
        public void SaveThenLoad_RoundtripsEveryKindOfEntry()
        {
            var saved = new EraseMarker { Identity = true };
            saved.QueueFiles.Add("1_a.json");
            saved.QueueFiles.Add("2_b.json.tmp");
            saved.AdIdFiles.Add("gaid");
            saved.AdIdFiles.Add("install_referrer.tmp");

            Assert.IsTrue(EraseMarker.Save(_testDir, saved));
            var loaded = EraseMarker.Load(_testDir);

            Assert.IsTrue(loaded.Identity);
            Assert.IsFalse(loaded.Unknown);
            CollectionAssert.AreEquivalent(new[] { "1_a.json", "2_b.json.tmp" }, loaded.QueueFiles);
            CollectionAssert.AreEquivalent(new[] { "gaid", "install_referrer.tmp" }, loaded.AdIdFiles);
        }

        [Test]
        public void Save_ListsFileNamesOnly_NeverPaths()
        {
            var saved = new EraseMarker();
            saved.QueueFiles.Add("1_a.json");
            saved.AdIdFiles.Add("gaid");
            EraseMarker.Save(_testDir, saved);

            CollectionAssert.AreEquivalent(
                new[] { "queue:1_a.json", "adid:gaid" },
                File.ReadAllLines(MarkerPath).Where(l => l.Length > 0).ToArray());
        }

        [Test]
        public void Save_WithNothingLeft_DeletesTheMarker()
        {
            var saved = new EraseMarker { Identity = true };
            EraseMarker.Save(_testDir, saved);
            Assert.IsTrue(File.Exists(MarkerPath), "precondition");

            Assert.IsTrue(EraseMarker.Save(_testDir, new EraseMarker()));

            Assert.IsFalse(File.Exists(MarkerPath));
            Assert.IsNull(EraseMarker.Load(_testDir));
        }

        [Test]
        public void Save_WithNothingLeft_AndNoFolder_IsFine()
        {
            Assert.IsTrue(EraseMarker.Save(Path.Combine(_testDir, "missing"), new EraseMarker()));
        }

        [Test]
        public void Save_WhenTheMarkerCannotBeWritten_ReturnsFalse()
        {
            // A folder where the file should be: nothing can be written over it on any platform.
            Directory.CreateDirectory(MarkerPath);

            Assert.IsFalse(EraseMarker.Save(_testDir, new EraseMarker { Identity = true }));
        }

        [TestCase("garbage")]
        [TestCase("queue:../../etc/passwd")]
        [TestCase("queue:..\\..\\file.json")]
        [TestCase("queue:sub/1_a.json")]
        [TestCase("queue:1_a.txt")]
        [TestCase("queue:")]
        [TestCase("adid:consent")]
        [TestCase("adid:../gaid")]
        [TestCase("adid:")]
        public void Load_ALineThatIsNotAnEntry_MarksEverythingUnknown(string line)
        {
            WriteMarker("identity\n" + line + "\n");

            var loaded = EraseMarker.Load(_testDir);

            Assert.IsTrue(loaded.Unknown, line);
            Assert.IsEmpty(loaded.QueueFiles, "a bad name is never kept, so it can never be deleted");
            Assert.IsEmpty(loaded.AdIdFiles);
        }

        [Test]
        public void Load_AnEmptyFile_IsUnknown()
        {
            WriteMarker("");

            Assert.IsTrue(EraseMarker.Load(_testDir).Unknown, "a marker is never saved empty, so this one was cut short");
        }

        [Test]
        public void Load_AFolderWhereTheFileShouldBe_IsUnknown()
        {
            Directory.CreateDirectory(MarkerPath);

            Assert.IsTrue(EraseMarker.Load(_testDir).Unknown);
        }

        [Test]
        public void Load_AcceptsWindowsLineEndingsAndBlankLines()
        {
            WriteMarker("identity\r\n\r\nqueue:1_a.json\r\n");

            var loaded = EraseMarker.Load(_testDir);

            Assert.IsFalse(loaded.Unknown);
            Assert.IsTrue(loaded.Identity);
            CollectionAssert.AreEqual(new[] { "1_a.json" }, loaded.QueueFiles.ToArray());
        }

        [Test]
        public void ClearIdentity_RemovesOnlyTheIdentityEntry()
        {
            var saved = new EraseMarker { Identity = true };
            saved.QueueFiles.Add("1_a.json");
            EraseMarker.Save(_testDir, saved);

            EraseMarker.ClearIdentity(_testDir);

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsFalse(loaded.Identity);
            CollectionAssert.AreEqual(new[] { "1_a.json" }, loaded.QueueFiles.ToArray());
        }

        [Test]
        public void ClearIdentity_WhenItIsTheLastEntry_DeletesTheMarker()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Identity = true });

            EraseMarker.ClearIdentity(_testDir);

            Assert.IsFalse(File.Exists(MarkerPath));
        }

        [Test]
        public void ClearIdentity_WithoutAMarker_DoesNothing()
        {
            Assert.DoesNotThrow(() => EraseMarker.ClearIdentity(_testDir));
            Assert.IsFalse(File.Exists(MarkerPath));
        }

        [Test]
        public void ClearIdentity_KeepsAnUnknownMarker()
        {
            WriteMarker("identity\nunknown\n");

            EraseMarker.ClearIdentity(_testDir);

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsTrue(loaded.Unknown, "the new identity does not settle the files that are not known");
            Assert.IsFalse(loaded.Identity);
        }

        [Test]
        public void Describe_NamesEachKindOnce()
        {
            var marker = new EraseMarker { Identity = true };
            marker.QueueFiles.Add("1_a.json");
            marker.QueueFiles.Add("2_b.json");
            marker.AdIdFiles.Add("gaid");

            Assert.AreEqual("the identity file, cached advertising ID files, queued event files", marker.Describe());
        }
    }
}
