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

        private static EraseMarker Sent(params string[] names)
        {
            var marker = new EraseMarker();
            foreach (var name in names) marker.SentFiles.Add(name);
            return marker;
        }

        [Test]
        public void Add_KeepsTheOtherEntries()
        {
            var saved = new EraseMarker { Identity = true };
            saved.QueueFiles.Add("1_a.json");
            saved.AdIdFiles.Add("gaid");
            saved.SentFiles.Add("0_sent.json");
            EraseMarker.Save(_testDir, saved);

            Assert.IsTrue(EraseMarker.Add(_testDir, Sent("2_b.json", "3_c.json")));

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsTrue(loaded.Identity);
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.QueueFiles);
            CollectionAssert.AreEquivalent(new[] { "gaid" }, loaded.AdIdFiles);
            CollectionAssert.AreEquivalent(new[] { "0_sent.json", "2_b.json", "3_c.json" }, loaded.SentFiles);
        }

        [Test]
        public void SaveThenLoad_RoundtripsSentFiles_AsTheirOwnEntry()
        {
            EraseMarker.Save(_testDir, Sent("1_a.json", "2_b.json.tmp"));

            CollectionAssert.AreEquivalent(new[] { "sent:1_a.json", "sent:2_b.json.tmp" },
                File.ReadAllLines(MarkerPath).Where(l => l.Length > 0).ToArray());
            var loaded = EraseMarker.Load(_testDir);
            CollectionAssert.AreEquivalent(new[] { "1_a.json", "2_b.json.tmp" }, loaded.SentFiles);
            Assert.IsEmpty(loaded.QueueFiles);
            Assert.IsFalse(loaded.Unknown);
        }

        [TestCase("sent:../../etc/passwd")]
        [TestCase("sent:sub/1_a.json")]
        [TestCase("sent:1_a.txt")]
        [TestCase("sent:")]
        public void Load_ASentLineThatIsNotAFileName_MarksEverythingUnknown(string line)
        {
            WriteMarker(line + "\n");

            var loaded = EraseMarker.Load(_testDir);

            Assert.IsTrue(loaded.Unknown, line);
            Assert.IsEmpty(loaded.SentFiles, "a bad name is never kept, so it can never be deleted");
        }

        [Test]
        public void SentFiles_AreNoEraseEntry_ButAreNeverRead()
        {
            var marker = Sent("1_a.json");

            Assert.IsFalse(marker.HasEraseEntries);
            Assert.IsFalse(marker.IsEmpty, "still saved, so it is deleted again later");
            Assert.AreEqual("", marker.Describe(), "a delivered file is never named in an erase error");
            Assert.IsTrue(marker.HidesQueueFile("1_a.json"));
            Assert.IsFalse(marker.HidesQueueFile("2_b.json"));
        }

        [Test]
        public void HidesQueueFile_IsTrueForEveryFileWhileUnknown()
        {
            Assert.IsTrue(new EraseMarker { Unknown = true }.HidesQueueFile("1_a.json"));
        }

        // Consent sync files the backend was done with

        private static EraseMarker Synced(params string[] names)
        {
            var marker = new EraseMarker();
            foreach (var name in names) marker.SyncedFiles.Add(name);
            return marker;
        }

        [Test]
        public void SaveThenLoad_RoundtripsSyncedFiles_AsTheirOwnEntry()
        {
            EraseMarker.Save(_testDir, Synced("1_a.json", "2_b.tmp"));

            CollectionAssert.AreEquivalent(new[] { "synced:1_a.json", "synced:2_b.tmp" },
                File.ReadAllLines(MarkerPath).Where(l => l.Length > 0).ToArray());
            var loaded = EraseMarker.Load(_testDir);
            CollectionAssert.AreEquivalent(new[] { "1_a.json", "2_b.tmp" }, loaded.SyncedFiles);
            Assert.IsEmpty(loaded.SentFiles);
            Assert.IsEmpty(loaded.QueueFiles);
            Assert.IsFalse(loaded.Unknown);
        }

        [TestCase("synced:../../etc/passwd")]
        [TestCase("synced:sub/1_a.json")]
        [TestCase("synced:..\\1_a.json")]
        [TestCase("synced:1_a.txt")]
        [TestCase("synced:")]
        public void Load_ASyncedLineThatIsNotAFileName_MarksEverythingUnknown(string line)
        {
            WriteMarker(line + "\n");

            var loaded = EraseMarker.Load(_testDir);

            Assert.IsTrue(loaded.Unknown, line);
            Assert.IsEmpty(loaded.SyncedFiles, "a bad name is never kept, so it can never be deleted");
        }

        [Test]
        public void SyncedFiles_AreNoEraseEntry_AndHideNoEventFile()
        {
            var marker = Synced("1_a.json");

            Assert.IsFalse(marker.HasEraseEntries);
            Assert.IsFalse(marker.IsEmpty, "still saved, so it is deleted again later");
            Assert.AreEqual("", marker.Describe(), "a handled consent file is never named in an erase error");
            Assert.IsFalse(marker.HidesQueueFile("1_a.json"), "it is not an event file");
        }

        [Test]
        public void Load_WithAnUnknownMarker_KeepsTheValidSyncedNames()
        {
            WriteMarker("synced:1_a.json\nsynced:../x.json\n");

            var loaded = EraseMarker.Load(_testDir);

            Assert.IsTrue(loaded.Unknown);
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.SyncedFiles);
        }

        [Test]
        public void SaveKeepingSynced_KeepsTheSyncedNames_AndReplacesTheRest()
        {
            var saved = Synced("1_a.json");
            saved.Identity = true;
            saved.QueueFiles.Add("2_b.json");
            EraseMarker.Save(_testDir, saved);

            var replacement = new EraseMarker { Unknown = true };
            Assert.IsTrue(EraseMarker.SaveKeepingSynced(_testDir, replacement));

            var loaded = EraseMarker.Load(_testDir);
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.SyncedFiles);
            Assert.IsTrue(loaded.Unknown);
            Assert.IsFalse(loaded.Identity, "the rest is replaced");
            Assert.IsEmpty(loaded.QueueFiles);
            Assert.IsEmpty(replacement.SyncedFiles, "the caller's list is not changed");
        }

        [Test]
        public void SaveKeepingSynced_WithNothingToKeep_AndNothingLeft_DeletesTheMarker()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Identity = true });

            Assert.IsTrue(EraseMarker.SaveKeepingSynced(_testDir, new EraseMarker()));

            Assert.IsFalse(File.Exists(MarkerPath));
        }

        [Test]
        public void SaveKeepingSynced_AlsoKeepsNamesThatWereNeverSaved()
        {
            MakeTheMarkerUnwritable();
            Assert.IsFalse(EraseMarker.Add(_testDir, Synced("1_a.json")));
            MakeTheMarkerWritable();

            Assert.IsTrue(EraseMarker.SaveKeepingSynced(_testDir, new EraseMarker { Unknown = true }));

            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, EraseMarker.Load(_testDir).SyncedFiles);
        }

        [Test]
        public void Add_WhenTheDiskRefuses_StillListsSyncedNamesInMemory()
        {
            MakeTheMarkerUnwritable();

            Assert.IsFalse(EraseMarker.Add(_testDir, Synced("1_a.json")));

            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, EraseMarker.Load(_testDir).SyncedFiles);
        }

        // Ending a retry

        private static EraseMarker Everything()
        {
            var marker = new EraseMarker { Identity = true };
            marker.QueueFiles.Add("1_a.json");
            marker.AdIdFiles.Add("gaid");
            marker.SentFiles.Add("2_s.json");
            marker.SyncedFiles.Add("3_c.json");
            return marker;
        }

        [Test]
        public void Resolve_DropsWhatWasHandled_KeepsWhatWasAddedMeanwhile_AndAddsTheSurvivors()
        {
            var meanwhile = Everything();
            meanwhile.QueueFiles.Add("5_new.json");
            meanwhile.SentFiles.Add("6_new.json");
            meanwhile.SyncedFiles.Add("7_new.json");
            meanwhile.AdIdFiles.Add("install_referrer");
            EraseMarker.Save(_testDir, meanwhile);
            var survivors = new EraseMarker();
            survivors.QueueFiles.Add("1_a.json");

            Assert.IsTrue(EraseMarker.Resolve(_testDir, Everything(), survivors));

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsFalse(loaded.Identity, "handled and gone");
            CollectionAssert.AreEquivalent(new[] { "1_a.json", "5_new.json" }, loaded.QueueFiles);
            CollectionAssert.AreEquivalent(new[] { "install_referrer" }, loaded.AdIdFiles);
            CollectionAssert.AreEquivalent(new[] { "6_new.json" }, loaded.SentFiles);
            CollectionAssert.AreEquivalent(new[] { "7_new.json" }, loaded.SyncedFiles);
        }

        [Test]
        public void Resolve_KeepsAnIdentityEntryTheRetryDidNotHandle()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Identity = true });
            var handled = new EraseMarker();
            handled.QueueFiles.Add("1_a.json");

            EraseMarker.Resolve(_testDir, handled, new EraseMarker());

            Assert.IsTrue(EraseMarker.Load(_testDir).Identity);
        }

        [Test]
        public void Resolve_KeepsTheIdentityEntryWhenTheResetFailed()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Identity = true });

            EraseMarker.Resolve(_testDir, new EraseMarker { Identity = true }, new EraseMarker { Identity = true });

            Assert.IsTrue(EraseMarker.Load(_testDir).Identity);
        }

        [Test]
        public void Resolve_ClearsUnknownOnlyWhenTheRetryErasedEverything()
        {
            EraseMarker.Save(_testDir, new EraseMarker { Unknown = true });

            EraseMarker.Resolve(_testDir, new EraseMarker(), new EraseMarker());
            Assert.IsTrue(EraseMarker.Load(_testDir).Unknown, "a retry that did not handle unknown leaves it");

            EraseMarker.Resolve(_testDir, new EraseMarker { Unknown = true }, new EraseMarker());
            Assert.IsNull(EraseMarker.Load(_testDir), "and one that did clears it");
        }

        [Test]
        public void Resolve_WithNothingLeft_DeletesTheMarker()
        {
            EraseMarker.Save(_testDir, Everything());

            Assert.IsTrue(EraseMarker.Resolve(_testDir, Everything(), new EraseMarker()));

            Assert.IsFalse(File.Exists(MarkerPath));
        }

        [Test]
        public void Resolve_WhenTheMarkerIsGone_WritesTheSurvivors()
        {
            var survivors = new EraseMarker();
            survivors.QueueFiles.Add("1_a.json");

            Assert.IsTrue(EraseMarker.Resolve(_testDir, Everything(), survivors));

            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, EraseMarker.Load(_testDir).QueueFiles);
        }

        [Test]
        public void Resolve_WhenTheDiskRefuses_KeepsTheResultInMemory()
        {
            MakeTheMarkerUnwritable();
            var listed = Everything();
            listed.SentFiles.Add("6_new.json");
            Assert.IsFalse(EraseMarker.Add(_testDir, listed), "precondition: the list only exists in memory");
            var survivors = new EraseMarker();
            survivors.QueueFiles.Add("1_a.json");

            Assert.IsFalse(EraseMarker.Resolve(_testDir, Everything(), survivors));

            var loaded = EraseMarker.Load(_testDir);
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.QueueFiles);
            CollectionAssert.AreEquivalent(new[] { "6_new.json" }, loaded.SentFiles);
            Assert.IsFalse(loaded.Identity);
            Assert.IsEmpty(loaded.SyncedFiles);
        }

        // A list that could not be saved

        // A folder where the marker's temporary file goes: nothing can be saved, on any platform.
        private void MakeTheMarkerUnwritable() => Directory.CreateDirectory(MarkerPath + ".tmp");

        private void MakeTheMarkerWritable() => Directory.Delete(MarkerPath + ".tmp");

        private static EraseMarker Listing(params string[] queueFiles)
        {
            var marker = new EraseMarker();
            foreach (var name in queueFiles) marker.QueueFiles.Add(name);
            return marker;
        }

        [Test]
        public void Load_AfterASaveFailed_StillReturnsTheList()
        {
            MakeTheMarkerUnwritable();
            var saved = new EraseMarker { Identity = true };
            saved.QueueFiles.Add("1_a.json");
            saved.AdIdFiles.Add("gaid");

            Assert.IsFalse(EraseMarker.Save(_testDir, saved));

            Assert.IsFalse(File.Exists(MarkerPath), "precondition: nothing reached the disk");
            var loaded = EraseMarker.Load(_testDir);
            Assert.IsTrue(loaded.Identity);
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.QueueFiles);
            CollectionAssert.AreEquivalent(new[] { "gaid" }, loaded.AdIdFiles);
        }

        [Test]
        public void Load_AfterASaveFailed_AlsoReturnsWhatIsOnDisk()
        {
            EraseMarker.Save(_testDir, Listing("1_a.json"));
            MakeTheMarkerUnwritable();

            Assert.IsFalse(EraseMarker.Add(_testDir, new EraseMarker { Identity = true }));

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsTrue(loaded.Identity, "the new entry");
            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, loaded.QueueFiles);
        }

        [Test]
        public void Add_WhenTheDiskRefuses_StillListsThemInMemory()
        {
            MakeTheMarkerUnwritable();

            Assert.IsFalse(EraseMarker.Add(_testDir, Sent("1_a.json")));

            CollectionAssert.AreEquivalent(new[] { "1_a.json" }, EraseMarker.Load(_testDir).SentFiles);
        }

        [Test]
        public void Load_ForAnotherFolder_DoesNotSeeTheList()
        {
            MakeTheMarkerUnwritable();
            EraseMarker.Save(_testDir, Listing("1_a.json"));

            Assert.IsNull(EraseMarker.Load(Path.Combine(_testDir, "other")));
        }

        [Test]
        public void Save_ThatWorks_DropsTheInMemoryList()
        {
            MakeTheMarkerUnwritable();
            EraseMarker.Save(_testDir, Listing("1_a.json"));
            MakeTheMarkerWritable();

            Assert.IsTrue(EraseMarker.Save(_testDir, Listing("2_b.json")));

            CollectionAssert.AreEqual(new[] { "2_b.json" }, EraseMarker.Load(_testDir).QueueFiles.ToArray(),
                "the saved list is the whole truth: 1_a.json was deleted since");
        }

        [Test]
        public void Save_WithNothingLeft_AfterASaveFailed_ClearsTheInMemoryList()
        {
            MakeTheMarkerUnwritable();
            EraseMarker.Save(_testDir, Listing("1_a.json"));

            EraseMarker.Save(_testDir, new EraseMarker());

            Assert.IsNull(EraseMarker.Load(_testDir), "nothing is left to hide");
        }

        [Test]
        public void Save_ThatFailsAgain_KeepsOnlyTheFilesStillThere()
        {
            MakeTheMarkerUnwritable();
            EraseMarker.Save(_testDir, Listing("1_a.json", "2_b.json"));

            Assert.IsFalse(EraseMarker.Save(_testDir, Listing("2_b.json")));

            CollectionAssert.AreEqual(new[] { "2_b.json" }, EraseMarker.Load(_testDir).QueueFiles.ToArray());
        }

        [Test]
        public void ClearIdentity_ForAnEntryThatWasNeverSaved_ClearsIt()
        {
            MakeTheMarkerUnwritable();
            EraseMarker.Add(_testDir, new EraseMarker { Identity = true });
            Assert.IsTrue(EraseMarker.Load(_testDir).Identity, "precondition");

            EraseMarker.ClearIdentity(_testDir);

            Assert.IsNull(EraseMarker.Load(_testDir));
        }

        [Test]
        public void ClearIdentity_WhenTheListWasNeverSaved_StillKeepsTheOtherEntries()
        {
            MakeTheMarkerUnwritable();
            var saved = Listing("1_a.json");
            saved.Identity = true;
            EraseMarker.Save(_testDir, saved);
            MakeTheMarkerWritable();

            EraseMarker.ClearIdentity(_testDir);

            var loaded = EraseMarker.Load(_testDir);
            Assert.IsFalse(loaded.Identity);
            CollectionAssert.AreEqual(new[] { "1_a.json" }, loaded.QueueFiles.ToArray());
            Assert.IsTrue(File.Exists(MarkerPath), "and the list reaches the disk once it can");
        }
    }
}
