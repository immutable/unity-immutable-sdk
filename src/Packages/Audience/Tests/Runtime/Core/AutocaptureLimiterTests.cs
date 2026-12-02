using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class AutocaptureLimiterTests
    {
        private const AutocaptureGroup Group = AutocaptureGroup.Scenes;

        private static AutocaptureLimiter MakeLimiter(Action<AutocaptureGroupConfig> tweak = null)
        {
            var config = new AutocaptureConfig();
            tweak?.Invoke(config.Scenes);
            return new AutocaptureLimiter(config);
        }

        private static string SessionId(int i) => new Guid(i, 0, 0, new byte[8]).ToString();

        [Test]
        public void TryAdmit_AdmitsUpToTheCapThenStops()
        {
            var limiter = MakeLimiter(g => g.MaxEventsPerSession = 3);

            var results = Enumerable.Range(0, 5)
                .Select(_ => limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1").allowed)
                .ToArray();

            Assert.AreEqual(new[] { true, true, true, false, false }, results);
        }

        [Test]
        public void TryAdmit_WarnsOncePerSession_AndANewSessionStartsFresh()
        {
            var limiter = MakeLimiter(g => g.MaxEventsPerSession = 1);
            limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1");

            Assert.AreEqual((false, true), limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1"));
            Assert.AreEqual((false, false), limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1"));

            Assert.IsTrue(limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s2").allowed);
            Assert.AreEqual((false, true), limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s2"));
        }

        [Test]
        public void TryAdmit_SwitchedOff_AdmitsNothing()
        {
            var limiter = MakeLimiter(g => g.Enabled = false);

            Assert.AreEqual((false, false), limiter.TryAdmit(Group, ConsentLevel.Full, "s1"));
        }

        [Test]
        public void TryAdmit_BelowMinimumConsent_AdmitsNothingAndKeepsTheCap()
        {
            var limiter = MakeLimiter(g => g.MaxEventsPerSession = 1);

            Assert.IsFalse(limiter.TryAdmit(Group, ConsentLevel.None, "s1").allowed);
            Assert.IsFalse(limiter.TryAdmit(Group, ConsentLevel.None, "s1").allowed);
            Assert.IsTrue(limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1").allowed,
                "events refused for consent must not spend the cap");
        }

        [TestCase(ConsentLevel.Anonymous)]
        [TestCase(ConsentLevel.Full)]
        public void TryAdmit_AtOrAboveMinimumConsent_Admits(ConsentLevel consent)
        {
            Assert.IsTrue(MakeLimiter().TryAdmit(Group, consent, "s1").allowed);
        }

        [Test]
        public void MinimumConsent_IsNeverNone()
        {
            foreach (AutocaptureGroup group in Enum.GetValues(typeof(AutocaptureGroup)))
                Assert.AreNotEqual(ConsentLevel.None, AutocaptureGroups.MinimumConsent(group), group.ToString());
        }

        // None of these carry free text. A group that does must be Full.
        [TestCase(AutocaptureGroup.Scenes, ConsentLevel.Anonymous)]
        [TestCase(AutocaptureGroup.FirstLaunch, ConsentLevel.Anonymous)]
        [TestCase(AutocaptureGroup.AppUpdated, ConsentLevel.Anonymous)]
        [TestCase(AutocaptureGroup.ButtonClicks, ConsentLevel.Anonymous)]
        public void MinimumConsent_MatchesWhatEachGroupCollects(AutocaptureGroup group, ConsentLevel expected)
        {
            Assert.AreEqual(expected, AutocaptureGroups.MinimumConsent(group));
        }

        [TestCase("scene_loaded", AutocaptureGroup.Scenes)]
        [TestCase("scene_unloaded", AutocaptureGroup.Scenes)]
        [TestCase("first_launch", AutocaptureGroup.FirstLaunch)]
        [TestCase("app_updated", AutocaptureGroup.AppUpdated)]
        public void TryNoteNameClash_GroupOn_NamesTheGroupOncePerName(string eventName, AutocaptureGroup expected)
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsTrue(limiter.TryNoteNameClash(eventName, ConsentLevel.Anonymous, out var group));
            Assert.AreEqual(expected, group);
            Assert.IsFalse(limiter.TryNoteNameClash(eventName, ConsentLevel.Anonymous, out _));
        }

        // Off by default, so a game that sends its own button_clicked is not
        // warned until it switches the group on.
        [Test]
        public void ButtonClicks_IsOffByDefaultAndAdmitsNothingUntilSwitchedOn()
        {
            var off = new AutocaptureLimiter(new AutocaptureConfig());
            var config = new AutocaptureConfig();
            config.ButtonClicks.Enabled = true;
            var on = new AutocaptureLimiter(config);

            Assert.IsFalse(off.IsEnabled(AutocaptureGroup.ButtonClicks));
            Assert.IsTrue(off.IsEnabled(AutocaptureGroup.Scenes));
            Assert.AreEqual((false, false), off.TryAdmit(AutocaptureGroup.ButtonClicks, ConsentLevel.Full, "s1"));
            Assert.IsFalse(off.TryNoteNameClash("button_clicked", ConsentLevel.Full, out _));

            Assert.IsTrue(on.TryAdmit(AutocaptureGroup.ButtonClicks, ConsentLevel.Anonymous, "s1").allowed);
            Assert.IsFalse(on.TryAdmit(AutocaptureGroup.ButtonClicks, ConsentLevel.None, "s1").allowed);
            Assert.IsTrue(on.TryNoteNameClash("button_clicked", ConsentLevel.Anonymous, out var group));
            Assert.AreEqual(AutocaptureGroup.ButtonClicks, group);
        }

        [Test]
        public void TryNoteNameClash_TwoNamesInOneGroup_WarnSeparately()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsTrue(limiter.TryNoteNameClash("scene_loaded", ConsentLevel.Anonymous, out _));
            Assert.IsTrue(limiter.TryNoteNameClash("scene_unloaded", ConsentLevel.Anonymous, out _));
        }

        [Test]
        public void TryNoteNameClash_GroupOff_NeverWarnsAndOtherGroupsStillDo()
        {
            var config = new AutocaptureConfig();
            config.FirstLaunch.Enabled = false;
            var limiter = new AutocaptureLimiter(config);

            Assert.IsFalse(limiter.TryNoteNameClash("first_launch", ConsentLevel.Full, out _));
            Assert.IsTrue(limiter.TryNoteNameClash("app_updated", ConsentLevel.Full, out _));
        }

        [TestCase("level_complete")]
        [TestCase("game_launch")]
        [TestCase("session_start")]
        [TestCase("Scene_Loaded")]
        [TestCase("")]
        public void TryNoteNameClash_AnyOtherName_NeverWarns(string eventName)
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsFalse(limiter.TryNoteNameClash(eventName, ConsentLevel.Full, out _));
        }

        [Test]
        public void TryNoteNameClash_BelowMinimumConsent_DoesNotWarnOrUseUpTheWarning()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsFalse(limiter.TryNoteNameClash("first_launch", ConsentLevel.None, out _));
            Assert.IsTrue(limiter.TryNoteNameClash("first_launch", ConsentLevel.Anonymous, out _));
        }

        [Test]
        public void TryNoteNameClash_ConcurrentCallers_WarnExactlyOnce()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());
            var warned = 0;

            Parallel.For(0, 400, i =>
            {
                if (limiter.TryNoteNameClash("scene_loaded", ConsentLevel.Anonymous, out var ignored))
                    Interlocked.Increment(ref warned);
            });

            Assert.AreEqual(1, warned);
        }

        [TestCase("game_launch")]
        [TestCase("session_start")]
        [TestCase("session_end")]
        [TestCase("session_heartbeat")]
        [TestCase("tracking_authorization_changed")]
        [TestCase("install_referrer_received")]
        public void TryNoteBuiltInClash_EachBuiltInName_WarnsOnceWhateverTheGroupSwitches(string eventName)
        {
            var config = new AutocaptureConfig();
            config.Scenes.Enabled = false;
            config.FirstLaunch.Enabled = false;
            config.AppUpdated.Enabled = false;
            var limiter = new AutocaptureLimiter(config);

            Assert.IsTrue(limiter.TryNoteBuiltInClash(eventName, ConsentLevel.Anonymous));
            Assert.IsFalse(limiter.TryNoteBuiltInClash(eventName, ConsentLevel.Anonymous));
        }

        [TestCase("level_complete")]
        [TestCase("scene_loaded")]
        [TestCase("Game_Launch")]
        [TestCase("")]
        public void TryNoteBuiltInClash_AnyOtherName_NeverWarns(string eventName)
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsFalse(limiter.TryNoteBuiltInClash(eventName, ConsentLevel.Full));
        }

        [Test]
        public void TryNoteBuiltInClash_ConsentNone_DoesNotWarnOrUseUpTheWarning()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());

            Assert.IsFalse(limiter.TryNoteBuiltInClash("game_launch", ConsentLevel.None));
            Assert.IsTrue(limiter.TryNoteBuiltInClash("game_launch", ConsentLevel.Anonymous));
        }

        [Test]
        public void TryNoteBuiltInClash_ConcurrentCallers_WarnExactlyOnce()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());
            var warned = 0;

            Parallel.For(0, 400, i =>
            {
                if (limiter.TryNoteBuiltInClash("session_start", ConsentLevel.Anonymous))
                    Interlocked.Increment(ref warned);
            });

            Assert.AreEqual(1, warned);
        }

        [Test]
        public void EventNames_EveryGroupHasNamesNoNameIsShared_AndTheGroupHasAConfigSwitch()
        {
            var seen = new System.Collections.Generic.HashSet<string>();
            foreach (AutocaptureGroup group in Enum.GetValues(typeof(AutocaptureGroup)))
            {
                var names = AutocaptureGroups.EventNames(group);
                Assert.IsNotEmpty(names, group.ToString());
                foreach (var name in names)
                {
                    Assert.IsTrue(seen.Add(name), $"{name} is claimed by two groups");
                    Assert.IsTrue(AutocaptureGroups.TryFindGroup(name, out var found), name);
                    Assert.AreEqual(group, found, name);
                }
                // The warning tells studios to set AudienceConfig.Autocapture.<group>.Enabled.
                Assert.IsNotNull(typeof(AutocaptureConfig).GetProperty(group.ToString()), group.ToString());
            }
        }

        [Test]
        public void TryAdmit_GroupsDoNotShareACap()
        {
            var limiter = new AutocaptureLimiter(new AutocaptureConfig());
            limiter.TryAdmit(AutocaptureGroup.FirstLaunch, ConsentLevel.Anonymous, "s1");

            Assert.IsFalse(limiter.TryAdmit(AutocaptureGroup.FirstLaunch, ConsentLevel.Anonymous, "s1").allowed);
            Assert.IsTrue(limiter.TryAdmit(AutocaptureGroup.AppUpdated, ConsentLevel.Anonymous, "s1").allowed);
        }

        [TestCase(5, 1.0, true)]
        [TestCase(5, 0.0, false)]
        [TestCase(5, 7.0, true)]
        [TestCase(5, -1.0, false)]
        [TestCase(5, double.NaN, false)]
        [TestCase(0, 1.0, false)]
        [TestCase(-5, 1.0, false)]
        public void TryAdmit_RateAndCapBoundaries_AreClamped(int cap, double rate, bool admitsFirst)
        {
            var limiter = MakeLimiter(g => { g.MaxEventsPerSession = cap; g.SessionSampleRate = rate; });

            Assert.AreEqual(admitsFirst, limiter.TryAdmit(Group, ConsentLevel.Full, "s1").allowed);
        }

        [Test]
        public void TryAdmit_Sampling_IsDecidedPerSessionAndMatchesTheRate()
        {
            var limiter = MakeLimiter(g => { g.SessionSampleRate = 0.1; g.MaxEventsPerSession = 5; });
            var sampledIn = 0;

            for (var i = 0; i < 10_000; i++)
            {
                var id = SessionId(i);
                var first = limiter.TryAdmit(Group, ConsentLevel.Full, id).allowed;
                var second = limiter.TryAdmit(Group, ConsentLevel.Full, id).allowed;
                Assert.AreEqual(first, second, "a session must be in or out for all its events");
                if (first) sampledIn++;
            }

            Assert.That(sampledIn, Is.InRange(900, 1100));
        }

        [Test]
        public void TryAdmit_IgnoresConfigEditsAfterConstruction()
        {
            var config = new AutocaptureConfig();
            var limiter = new AutocaptureLimiter(config);

            config.Scenes.Enabled = false;

            Assert.IsTrue(limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1").allowed);
        }

        [Test]
        public void TryAdmit_ConcurrentCallers_NeverExceedTheCap()
        {
            var limiter = MakeLimiter(g => g.MaxEventsPerSession = 50);
            var admitted = 0;

            Parallel.For(0, 800, _ =>
            {
                if (limiter.TryAdmit(Group, ConsentLevel.Anonymous, "s1").allowed)
                    Interlocked.Increment(ref admitted);
            });

            Assert.AreEqual(50, admitted);
        }
    }
}
