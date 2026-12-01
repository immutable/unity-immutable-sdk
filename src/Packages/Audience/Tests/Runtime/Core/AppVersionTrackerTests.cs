using System.IO;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class AppVersionTrackerTests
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
        public void Observe_NewInstall_IsFirstLaunch_ThenNothingOnTheNextLaunch()
        {
            Assert.AreEqual((AppLaunchKind.FirstLaunch, (string)null), AppVersionTracker.Observe(_testDir, "1.0.0", hadPriorState: false));
            Assert.AreEqual((AppLaunchKind.None, (string)null), AppVersionTracker.Observe(_testDir, "1.0.0", hadPriorState: false));
        }

        [Test]
        public void Observe_ExistingPlayerWithoutAVersionFile_IsRecordedWithoutAnEvent()
        {
            Assert.AreEqual((AppLaunchKind.None, (string)null), AppVersionTracker.Observe(_testDir, "1.0.0", hadPriorState: true));

            Assert.AreEqual((AppLaunchKind.Updated, "1.0.0"), AppVersionTracker.Observe(_testDir, "1.1.0", hadPriorState: true));
        }

        [Test]
        public void Observe_ChangedVersion_IsUpdatedWithThePreviousVersion()
        {
            AppVersionTracker.Observe(_testDir, "1.0.0", hadPriorState: false);

            Assert.AreEqual((AppLaunchKind.Updated, "1.0.0"), AppVersionTracker.Observe(_testDir, "1.1.0", hadPriorState: false));
            Assert.AreEqual((AppLaunchKind.None, (string)null), AppVersionTracker.Observe(_testDir, "1.1.0", hadPriorState: false));
        }

        [TestCase(null)]
        [TestCase("")]
        public void Observe_UnknownVersion_ReportsNothingAndWritesNothing(string version)
        {
            Assert.AreEqual((AppLaunchKind.None, (string)null), AppVersionTracker.Observe(_testDir, version, hadPriorState: false));
            Assert.IsFalse(File.Exists(AudiencePaths.AppVersionFile(_testDir)));
        }

        [Test]
        public void Observe_WhenTheVersionCannotBeSaved_StillReportsTheEvent()
        {
            var blocked = Path.Combine(_testDir, "blocked");
            File.WriteAllText(blocked, string.Empty);

            Assert.AreEqual(AppLaunchKind.FirstLaunch, AppVersionTracker.Observe(blocked, "1.0.0", hadPriorState: false).kind);
        }

        [Test]
        public void HadPriorState_IsTrueOnlyWhenTheSdkFolderExists()
        {
            Assert.IsFalse(AppVersionTracker.HadPriorState(_testDir));

            Directory.CreateDirectory(AudiencePaths.QueueDir(_testDir));
            Assert.IsTrue(AppVersionTracker.HadPriorState(_testDir));
        }
    }
}
