#nullable enable

using System;
using System.IO;
using NUnit.Framework;
using Immutable.Audience.Unity.Mobile;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class GAIDBridgeTests
    {
        private string _testDir = null!;
        private Action<Action<AdIdReading?>> _originalStartReadImpl = null!;

        [SetUp]
        public void SetUp()
        {
            _testDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_testDir);
            _originalStartReadImpl = GAIDBridge.StartReadImpl;
        }

        [TearDown]
        public void TearDown()
        {
            GAIDBridge.StartReadImpl = _originalStartReadImpl;
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        [Test]
        public void StartRead_HandsTheReadingToTheCaller()
        {
            GAIDBridge.StartReadImpl = done => done(new AdIdReading("abc", limitAdTracking: false));
            AdIdReading? result = null;
            var calls = 0;

            GAIDBridge.StartRead(r => { calls++; result = r; });

            Assert.AreEqual(1, calls);
            Assert.AreEqual("abc", result!.Value.Gaid);
            Assert.IsFalse(result.Value.LimitAdTracking);
        }

        [Test]
        public void StartRead_FailedRead_HandsOverNull()
        {
            GAIDBridge.StartReadImpl = done => done(null);
            var called = false;
            AdIdReading? result = new AdIdReading("x", false);

            GAIDBridge.StartRead(r => { called = true; result = r; });

            Assert.IsTrue(called);
            Assert.IsNull(result);
        }

        [Test]
        public void StartRead_EveryCallReadsAgain_NothingIsReused()
        {
            var reads = 0;
            GAIDBridge.StartReadImpl = done => done(new AdIdReading("id-" + ++reads, false));
            string? first = null, second = null;

            GAIDBridge.StartRead(r => first = r!.Value.Gaid);
            GAIDBridge.StartRead(r => second = r!.Value.Gaid);

            Assert.AreEqual("id-1", first);
            Assert.AreEqual("id-2", second);
        }

        [Test]
        public void StartRead_WritesNothingToDisk()
        {
            GAIDBridge.StartReadImpl = done => done(new AdIdReading("abc", limitAdTracking: false));

            GAIDBridge.StartRead(_ => { });

            Assert.IsEmpty(Directory.GetFileSystemEntries(_testDir));
        }
    }
}
