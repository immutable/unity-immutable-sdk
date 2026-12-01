#nullable enable

using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class AudienceConfigTests
    {
        [Test]
        public void EnableMobileAttribution_DefaultsToFalse()
        {
            // Default-off matters: a studio that never opts in must ship a
            // clean binary, no AD_ID permission, NSPrivacyTracking false.
            var config = new AudienceConfig();
            Assert.IsFalse(config.EnableMobileAttribution);
        }

        [Test]
        public void SKAdNetworkIds_DefaultsToNull()
        {
            var config = new AudienceConfig();
            Assert.IsNull(config.SKAdNetworkIds);
        }

        [Test]
        public void EnableMobileAttribution_RoundTrips()
        {
            var config = new AudienceConfig { EnableMobileAttribution = true };
            Assert.IsTrue(config.EnableMobileAttribution);
        }

        [Test]
        public void SKAdNetworkIds_RoundTrips()
        {
            var ids = new[] { "abc123.skadnetwork", "def456.skadnetwork" };
            var config = new AudienceConfig { SKAdNetworkIds = ids };
            Assert.AreSame(ids, config.SKAdNetworkIds);
        }

        [Test]
        public void TestMode_DefaultsToFalse()
        {
            var config = new AudienceConfig();
            Assert.IsFalse(config.TestMode);
        }

        [Test]
        public void TestMode_RoundTrips()
        {
            var config = new AudienceConfig { TestMode = true };
            Assert.IsTrue(config.TestMode);
        }

        [Test]
        public void Autocapture_DefaultsToScenesOnWithCapAndFullSampling()
        {
            // Defaults are hard to change after release: a studio updating the
            // SDK gets these without touching config.
            var group = new AudienceConfig().Autocapture.Scenes;

            Assert.IsTrue(group.Enabled);
            Assert.AreEqual(50, group.MaxEventsPerSession);
            Assert.AreEqual(1.0, group.SessionSampleRate);
        }

        [Test]
        public void Autocapture_LifecycleGroupsDefaultToOnWithACapOfOne()
        {
            var autocapture = new AudienceConfig().Autocapture;

            foreach (var group in new[] { autocapture.FirstLaunch, autocapture.AppUpdated })
            {
                Assert.IsTrue(group.Enabled);
                Assert.AreEqual(1, group.MaxEventsPerSession);
                Assert.AreEqual(1.0, group.SessionSampleRate);
            }
        }
    }
}
