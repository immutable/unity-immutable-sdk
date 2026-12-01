using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class PendingAutocaptureTests
    {
        [Test]
        public void TryHold_BelowTheGroupMinimum_HoldsTheEvent()
        {
            var pending = new PendingAutocapture();

            var held = pending.TryHold(() => ConsentLevel.None, AutocaptureGroup.FirstLaunch, "first_launch", null);

            Assert.IsTrue(held);
            var items = pending.TakeAll();
            Assert.AreEqual(1, items.Length);
            Assert.AreEqual(AutocaptureGroup.FirstLaunch, items[0].Group);
            Assert.AreEqual("first_launch", items[0].EventName);
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.Full)]
        public void TryHold_AtOrAboveTheMinimum_HoldsNothing(ConsentLevel level)
        {
            var pending = new PendingAutocapture();

            Assert.IsFalse(pending.TryHold(() => level, AutocaptureGroup.FirstLaunch, "first_launch", null));
            Assert.IsEmpty(pending.TakeAll());
        }

        [Test]
        public void TakeAll_EmptiesTheHolder()
        {
            var pending = new PendingAutocapture();
            pending.TryHold(() => ConsentLevel.None, AutocaptureGroup.AppUpdated, "app_updated", null);

            Assert.AreEqual(1, pending.TakeAll().Length);
            Assert.IsEmpty(pending.TakeAll());
        }

        [Test]
        public void Clear_DropsWhatIsHeld()
        {
            var pending = new PendingAutocapture();
            pending.TryHold(() => ConsentLevel.None, AutocaptureGroup.FirstLaunch, "first_launch", null);

            pending.Clear();

            Assert.IsEmpty(pending.TakeAll());
        }

        [Test]
        public void TryHold_ReadsTheLevelAtTheMomentOfTheCheck()
        {
            var pending = new PendingAutocapture();
            var level = ConsentLevel.None;

            Assert.IsTrue(pending.TryHold(() => level, AutocaptureGroup.FirstLaunch, "first_launch", null));
            level = ConsentLevel.Anonymous;
            Assert.IsFalse(pending.TryHold(() => level, AutocaptureGroup.AppUpdated, "app_updated", null));
        }
    }
}
