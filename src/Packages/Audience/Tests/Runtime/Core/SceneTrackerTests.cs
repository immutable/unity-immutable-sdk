using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class SceneTrackerTests
    {
        [Test]
        public void RecordLoad_SingleBecomesTheCurrentScreen_AndReportsThePreviousOne()
        {
            var tracker = new SceneTracker();

            Assert.IsNull(tracker.RecordLoad("Menu", additive: false));
            Assert.AreEqual("Menu", tracker.RecordLoad("Level", additive: false));
            Assert.AreEqual("Level", tracker.RecordLoad("Level", additive: false), "a reload reports itself");
        }

        [Test]
        public void RecordLoad_AdditiveDoesNotChangeTheCurrentScreen()
        {
            var tracker = new SceneTracker();
            tracker.RecordLoad("Level", additive: false);

            Assert.AreEqual("Level", tracker.RecordLoad("Settings", additive: true));
            Assert.AreEqual("Level", tracker.RecordLoad("Hud", additive: true), "overlays report the screen they opened on");
        }

        [Test]
        public void TryRecordUnload_OnlyForTrackedAdditiveScenes_AndOnlyOnce()
        {
            var tracker = new SceneTracker();
            tracker.TrackAdditive(7, "Settings");

            Assert.IsFalse(tracker.TryRecordUnload(99, out _), "unknown handles, including single-mode scenes");
            Assert.IsTrue(tracker.TryRecordUnload(7, out var name));
            Assert.AreEqual("Settings", name);
            Assert.IsFalse(tracker.TryRecordUnload(7, out _), "an unload is reported once");
        }

        [Test]
        public void TryRecordUnload_SeparatesTwoScenesWithTheSameName()
        {
            var tracker = new SceneTracker();
            tracker.TrackAdditive(1, "Panel");
            tracker.TrackAdditive(2, "Panel");

            Assert.IsTrue(tracker.TryRecordUnload(1, out _));
            Assert.IsTrue(tracker.TryRecordUnload(2, out _));
        }

        [Test]
        public void ForgetAdditive_DropsEveryTrackedScene()
        {
            var tracker = new SceneTracker();
            tracker.TrackAdditive(1, "Settings");

            tracker.ForgetAdditive();

            Assert.IsFalse(tracker.TryRecordUnload(1, out _));
        }
    }
}
