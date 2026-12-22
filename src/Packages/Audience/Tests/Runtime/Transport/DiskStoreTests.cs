using System;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class DiskStoreTests
    {
        private string _testDir;
        private DiskStore _store;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _store = new DiskStore(_testDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        [Test]
        public void Write_CreatesJsonFile_InQueueDirectory()
        {
            _store.Write("{\"event\":\"test\"}");

            var queueDir = AudiencePaths.QueueDir(_testDir);
            var files = Directory.GetFiles(queueDir, "*.json");
            Assert.AreEqual(1, files.Length, "should have written exactly one event file");
        }

        [Test]
        public void Write_FileContents_MatchInputJson()
        {
            const string json = "{\"event\":\"pageview\",\"userId\":\"u1\"}";
            _store.Write(json);

            var queueDir = AudiencePaths.QueueDir(_testDir);
            var file = Directory.GetFiles(queueDir, "*.json").Single();
            Assert.AreEqual(json, File.ReadAllText(file));
        }

        [Test]
        public void ReadBatch_ReturnsOldestFirst()
        {
            // Write events with a small delay to guarantee different ticks in filenames
            _store.Write("{\"seq\":1}");
            Thread.Sleep(10);
            _store.Write("{\"seq\":2}");
            Thread.Sleep(10);
            _store.Write("{\"seq\":3}");

            var batch = _store.ReadBatch(10);

            Assert.AreEqual(3, batch.Count);
            // Filenames are {ticks}_{uuid}.json: lexicographic sort == oldest first
            var names = batch.Select(Path.GetFileName).ToList();
            Assert.That(names, Is.Ordered.Ascending);
        }

        [Test]
        public void ReadBatch_RespectsMaxSize()
        {
            for (var i = 0; i < 5; i++)
            {
                _store.Write($"{{\"i\":{i}}}");
                Thread.Sleep(5);
            }

            var batch = _store.ReadBatch(3);
            Assert.AreEqual(3, batch.Count);
        }

        [Test]
        public void ReadBatch_ClampsToMaxBatchSize()
        {
            for (var i = 0; i < Constants.MaxBatchSize + 10; i++)
                _store.Write($"{{\"i\":{i}}}");

            var batch = _store.ReadBatch(Constants.MaxBatchSize + 10);
            Assert.LessOrEqual(batch.Count, Constants.MaxBatchSize);
        }

        [Test]
        public void ReadBatch_ExcludesAndDeletesStaleFiles()
        {
            _store.Write("{\"fresh\":true}");

            // Manually plant a stale file (ticks from 31 days ago)
            var staleTime = DateTime.UtcNow.AddDays(-(Constants.StaleEventDays + 1));
            var staleName = $"{staleTime.Ticks}_{Guid.NewGuid():N}.json";
            var queueDir = AudiencePaths.QueueDir(_testDir);
            File.WriteAllText(Path.Combine(queueDir, staleName), "{\"stale\":true}");

            var batch = _store.ReadBatch(10);

            Assert.AreEqual(1, batch.Count, "stale file should be excluded from batch");
            Assert.IsFalse(File.Exists(Path.Combine(queueDir, staleName)), "stale file should be deleted");
        }

        [Test]
        public void ReadBatch_ExcludesAndDeletesFutureSkewedFiles()
        {
            _store.Write("{\"fresh\":true}");

            var skewedTime = DateTime.UtcNow.AddHours(Constants.MaxClockSkewFutureHours + 1);
            var skewedName = $"{skewedTime.Ticks}_{Guid.NewGuid():N}.json";
            var queueDir = AudiencePaths.QueueDir(_testDir);
            File.WriteAllText(Path.Combine(queueDir, skewedName), "{\"skewed\":true}");

            var batch = _store.ReadBatch(10);

            Assert.AreEqual(1, batch.Count, "future-skewed file should be excluded from batch");
            Assert.IsFalse(File.Exists(Path.Combine(queueDir, skewedName)), "future-skewed file should be deleted");
        }

        [Test]
        public void Delete_RemovesSpecifiedFiles()
        {
            _store.Write("{\"a\":1}");
            _store.Write("{\"b\":2}");

            var batch = _store.ReadBatch(10);
            Assert.AreEqual(2, batch.Count);

            _store.Delete(batch);

            Assert.AreEqual(0, _store.Count());
        }

        [Test]
        public void DeleteAll_AlsoRemovesAHalfWrittenEventFile()
        {
            _store.Write("{\"event\":\"done\"}");
            var queueDir = AudiencePaths.QueueDir(_testDir);
            var stray = Path.Combine(queueDir, "1_abandoned.json.tmp");
            File.WriteAllText(stray, "{}");

            _store.DeleteAll();

            Assert.IsEmpty(Directory.GetFiles(queueDir), "a write that never finished holds an event too");
        }

        [Test]
        public void DeleteAll_ReturnsTrue_WhenEverythingIsDeletedOrNothingIsThere()
        {
            Assert.IsTrue(_store.DeleteAll(), "an empty queue is erased");

            _store.Write("{\"event\":\"done\"}");
            File.WriteAllText(Path.Combine(AudiencePaths.QueueDir(_testDir), "1_abandoned.json.tmp"), "{}");

            Assert.IsTrue(_store.DeleteAll());
            Assert.AreEqual(0, Directory.GetFiles(AudiencePaths.QueueDir(_testDir)).Length);
        }

        [Test]
        public void DeleteAll_ReturnsTrue_WhenTheQueueFolderIsGone()
        {
            Directory.Delete(AudiencePaths.QueueDir(_testDir), recursive: true);

            Assert.IsTrue(_store.DeleteAll());
        }

        [TestCase("*.json")]
        [TestCase("*.json.tmp")]
        public void DeleteAll_ReturnsFalse_WhenAFileCannotBeDeleted(string pattern)
        {
            var queueDir = AudiencePaths.QueueDir(_testDir);
            var stuck = Path.Combine(queueDir, pattern == "*.json" ? "1_stuck.json" : "1_stuck.json.tmp");
            File.WriteAllText(stuck, "{}");
            _store.Write("{\"event\":\"other\"}");
            TestDefaults.BlockDelete(stuck);
            try
            {
                Assert.IsFalse(_store.DeleteAll());
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }

            Assert.IsTrue(File.Exists(stuck), "precondition: the file really could not be deleted");
            Assert.IsTrue(_store.DeleteAll(), "once the file can be deleted the next erase succeeds");
        }

        // Files an earlier erase could not delete

        private static string NameOf(string path) => Path.GetFileName(path);

        private string WriteEvent(string json)
        {
            _store.Write(json);
            // File names start with the ticks, so the last one by name is the newest.
            return Directory.GetFiles(AudiencePaths.QueueDir(_testDir), "*.json")
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).Last();
        }

        [Test]
        public void ReadBatch_SkipsTheFilesAnEraseLeftBehind()
        {
            var stuck = WriteEvent("{\"event\":\"stuck\"}");
            Thread.Sleep(5);
            var other = WriteEvent("{\"event\":\"other\"}");
            var marker = new EraseMarker();
            marker.QueueFiles.Add(NameOf(stuck));
            EraseMarker.Save(_testDir, marker);

            var batch = _store.ReadBatch(10);

            CollectionAssert.AreEqual(new[] { other }, batch.ToArray());
            Assert.IsTrue(File.Exists(stuck), "the file is left alone: not read, not deleted");
        }

        [Test]
        public void ReadBatch_SkippedFilesDoNotUseUpTheBatch()
        {
            var stuck = WriteEvent("{\"event\":\"stuck\"}");
            Thread.Sleep(5);
            var other = WriteEvent("{\"event\":\"other\"}");
            var marker = new EraseMarker();
            marker.QueueFiles.Add(NameOf(stuck));
            EraseMarker.Save(_testDir, marker);

            CollectionAssert.AreEqual(new[] { other }, _store.ReadBatch(1).ToArray());
        }

        [Test]
        public void ReadBatch_WithAnUnknownMarker_ReturnsNothing()
        {
            WriteEvent("{\"event\":\"a\"}");
            File.WriteAllText(AudiencePaths.ErasePendingFile(_testDir), "garbage");

            Assert.IsEmpty(_store.ReadBatch(10), "no file can be told apart from a survivor");
        }

        [Test]
        public void ReadBatch_WithAMarkerForOtherFiles_ReturnsTheRest()
        {
            var file = WriteEvent("{\"event\":\"a\"}");
            var marker = new EraseMarker { Identity = true };
            marker.AdIdFiles.Add("gaid");
            EraseMarker.Save(_testDir, marker);

            CollectionAssert.AreEqual(new[] { file }, _store.ReadBatch(10).ToArray());
        }

        [Test]
        public void DeleteAll_NamesTheFilesItCouldNotDelete()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = Path.Combine(AudiencePaths.QueueDir(_testDir), "1_stuck.json");
            File.WriteAllText(stuck, "{}");
            var survivors = new EraseMarker();
            TestDefaults.BlockDelete(stuck);
            try
            {
                Assert.IsFalse(_store.DeleteAll(survivors));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }

            CollectionAssert.AreEqual(new[] { "1_stuck.json" }, survivors.QueueFiles.ToArray());
            Assert.IsFalse(survivors.Unknown);
        }

        [Test]
        public void DeleteAll_WhenEverythingIsDeleted_NamesNothing()
        {
            _store.Write("{\"event\":\"a\"}");
            var survivors = new EraseMarker();

            Assert.IsTrue(_store.DeleteAll(survivors));

            Assert.IsTrue(survivors.IsEmpty);
        }

        [Test]
        public void DeleteNamed_DeletesOnlyTheNamedFiles()
        {
            var named = WriteEvent("{\"event\":\"named\"}");
            Thread.Sleep(5);
            var other = WriteEvent("{\"event\":\"other\"}");
            var survivors = new EraseMarker();

            Assert.IsTrue(_store.DeleteNamed(new[] { NameOf(named), "1_missing.json" }, survivors));

            Assert.IsFalse(File.Exists(named));
            Assert.IsTrue(File.Exists(other), "events queued since the erase are kept");
            Assert.IsTrue(survivors.IsEmpty);
        }

        [Test]
        public void DeleteNamed_NamesTheFilesItCouldNotDelete()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = WriteEvent("{\"event\":\"stuck\"}");
            var survivors = new EraseMarker();
            TestDefaults.BlockDelete(stuck);
            try
            {
                Assert.IsFalse(_store.DeleteNamed(new[] { NameOf(stuck) }, survivors));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }

            CollectionAssert.AreEqual(new[] { NameOf(stuck) }, survivors.QueueFiles.ToArray());
        }

        [Test]
        public void Delete_DeletesTheFiles_AndListsNothing()
        {
            var sent = WriteEvent("{\"event\":\"sent\"}");

            _store.Delete(new[] { sent });

            Assert.IsFalse(File.Exists(sent));
            Assert.IsNull(EraseMarker.Load(_testDir));
        }

        [Test]
        public void Delete_ListsAFileItCouldNotDelete_SoItIsNeverReadAgain()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = WriteEvent("{\"event\":\"sent\"}");
            TestDefaults.BlockDelete(stuck);
            try
            {
                _store.Delete(new[] { stuck });

                var listed = EraseMarker.Load(_testDir);
                CollectionAssert.AreEqual(new[] { NameOf(stuck) }, listed.SentFiles.ToArray());
                Assert.IsEmpty(listed.QueueFiles, "it was delivered, not erased");
                Assert.IsFalse(listed.HasEraseEntries);
                Assert.IsTrue(File.Exists(stuck), "precondition: the file really is still there");
                Assert.IsEmpty(_store.ReadBatch(10), "it would be sent again");
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void Delete_WhenTheListCannotBeSaved_StillSkipsTheFileForTheRestOfTheRun()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            // A folder where the marker's temporary file goes: nothing can be saved, on any platform.
            Directory.CreateDirectory(AudiencePaths.ErasePendingFile(_testDir) + ".tmp");
            var stuck = WriteEvent("{\"event\":\"sent\"}");
            TestDefaults.BlockDelete(stuck);
            try
            {
                _store.Delete(new[] { stuck });

                Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)), "precondition: no list on disk");
                Assert.IsEmpty(_store.ReadBatch(10));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void Delete_ListsOnlyTheFilesItCouldNotDelete()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = WriteEvent("{\"event\":\"stuck\"}");
            TestDefaults.BlockDelete(stuck);
            try
            {
                // A file that is already gone counts as deleted.
                _store.Delete(new[] { stuck, Path.Combine(AudiencePaths.QueueDir(_testDir), "1_gone.json") });

                CollectionAssert.AreEqual(new[] { NameOf(stuck) }, EraseMarker.Load(_testDir).SentFiles.ToArray());
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void Count_DoesNotCountTheFilesTheMarkerLists()
        {
            var listed = WriteEvent("{\"event\":\"listed\"}");
            Thread.Sleep(5);
            WriteEvent("{\"event\":\"other\"}");
            var marker = new EraseMarker();
            marker.QueueFiles.Add(NameOf(listed));
            EraseMarker.Save(_testDir, marker);

            Assert.AreEqual(1, _store.Count(), "a listed file is never sent");
        }

        [Test]
        public void Count_DoesNotCountDeliveredFilesTheMarkerLists()
        {
            var delivered = WriteEvent("{\"event\":\"delivered\"}");
            Thread.Sleep(5);
            WriteEvent("{\"event\":\"other\"}");
            var marker = new EraseMarker();
            marker.SentFiles.Add(NameOf(delivered));
            EraseMarker.Save(_testDir, marker);

            Assert.AreEqual(1, _store.Count());
            CollectionAssert.DoesNotContain(_store.ReadBatch(10), delivered);
        }

        [Test]
        public void DeleteSent_DeletesTheNamedFiles_AndKeepsThoseThatStay()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = WriteEvent("{\"event\":\"stuck\"}");
            var survivors = new EraseMarker();
            TestDefaults.BlockDelete(stuck);
            try
            {
                Assert.IsFalse(_store.DeleteSent(new[] { NameOf(stuck), "1_gone.json" }, survivors));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }

            CollectionAssert.AreEqual(new[] { NameOf(stuck) }, survivors.SentFiles.ToArray());
            Assert.IsEmpty(survivors.QueueFiles, "a delivered file that stays is not an erase failure");
            Assert.IsTrue(_store.DeleteSent(new[] { NameOf(stuck) }, new EraseMarker()), "free now");
        }

        [Test]
        public void Count_WithAnUnknownMarker_IsZero()
        {
            WriteEvent("{\"event\":\"a\"}");
            WriteEvent("{\"event\":\"b\"}");
            File.WriteAllText(AudiencePaths.ErasePendingFile(_testDir), "garbage");

            Assert.AreEqual(0, _store.Count(), "no file can be told apart from a survivor, so none is sent");
        }

        [Test]
        public void Count_WithAMarkerForOtherFiles_CountsEveryEventFile()
        {
            WriteEvent("{\"event\":\"a\"}");
            var marker = new EraseMarker { Identity = true };
            marker.AdIdFiles.Add("gaid");
            EraseMarker.Save(_testDir, marker);

            Assert.AreEqual(1, _store.Count());
        }

        [Test]
        public void Count_WhenTheListCouldNotBeSaved_StillLeavesOutTheFilesOnIt()
        {
            var listed = WriteEvent("{\"event\":\"listed\"}");
            Directory.CreateDirectory(AudiencePaths.ErasePendingFile(_testDir) + ".tmp");
            var marker = new EraseMarker();
            marker.QueueFiles.Add(NameOf(listed));

            Assert.IsFalse(EraseMarker.Save(_testDir, marker), "precondition: the list is not on disk");

            Assert.AreEqual(0, _store.Count());
        }

        [Test]
        public void Count_ReflectsNumberOfFilesOnDisk()
        {
            Assert.AreEqual(0, _store.Count());

            _store.Write("{\"x\":1}");
            _store.Write("{\"x\":2}");

            Assert.AreEqual(2, _store.Count());
        }

        [Test]
        public void ReadBatch_EmptyQueue_ReturnsEmpty()
        {
            var batch = _store.ReadBatch(10);
            Assert.AreEqual(0, batch.Count);
        }

        [Test]
        public void ReadBatch_ZeroMaxSize_ReturnsEmpty()
        {
            _store.Write("{\"x\":1}");
            var batch = _store.ReadBatch(0);
            Assert.AreEqual(0, batch.Count);
        }

        [Test]
        public void CrashRecovery_PicksUpFilesFromPreviousRun()
        {
            // Simulate a previous run by writing a file directly
            var queueDir = AudiencePaths.QueueDir(_testDir);
            var survivingName = $"{DateTime.UtcNow.Ticks}_{Guid.NewGuid():N}.json";
            File.WriteAllText(Path.Combine(queueDir, survivingName), "{\"survived\":true}");

            // Create a new DiskStore instance pointing at the same path (simulates restart)
            var store2 = new DiskStore(_testDir);
            var batch = store2.ReadBatch(10);

            Assert.AreEqual(1, batch.Count, "crash-surviving file should be picked up on next init");
        }
    }
}
