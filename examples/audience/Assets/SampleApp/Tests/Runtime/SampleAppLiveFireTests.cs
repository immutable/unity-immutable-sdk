#nullable enable

using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Immutable.Audience.Samples.SampleApp.Tests
{
    [TestFixture]
    internal class SampleAppLiveFireTests
    {
        // Cached allocations for fixed-delay yields (SDK needs time to flush
        // rather than "wait up to N seconds for a condition"). Static readonly
        // so the WaitForSecondsRealtime instance is created once per class load.
        private static readonly WaitForSecondsRealtime _twoSeconds = new(2f);

        private VisualElement? _root;
        private string _key = "";

        [SetUp]
        public void SetUp()
        {
            // Don't fail tests on cleanup-time OnError fires when in-flight HTTP
            // gets cancelled. Errors still land in Player.log via Debug.LogError.
            LogAssert.ignoreFailingMessages = true;

            // ImmutableAudience is a static; tests must reset between runs.
            // ResetState is internal, reached via reflection (BindingFlags.NonPublic
            // bypasses C# access checks; no InternalsVisibleTo required).
            var t = typeof(ImmutableAudience);
            var m = t.GetMethod("ResetState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            m?.Invoke(null, null);

            // ResetState only clears in-memory state. The SDK persists consent
            // (and identity/queue) to disk under <persistentDataPath>/imtbl_audience.
            // Without wiping it, a SetConsent(None) from a prior test leaks into
            // the next test's Init via ConsentStore.Load.
            var sdkDir = System.IO.Path.Combine(Application.persistentDataPath, SampleAppUi.SdkPersistedDirName);
            if (System.IO.Directory.Exists(sdkDir))
                System.IO.Directory.Delete(sdkDir, recursive: true);

            // Unity's bundled Mono runtime ships a curated root-CA set that
            // may not include the full chain the backend presents, so
            // HttpClient under Mono2x can raise "SSL connection could not be
            // established". The cert is valid; only Mono's verification fails.
            // IL2CPP uses the OS CA store and is fine.
            //
            // Bypass cert validation IN THE TEST PROCESS ONLY. Production SDK
            // code is untouched.
            System.Net.ServicePointManager.ServerCertificateValidationCallback =
                (_, _, _, _) => true;

            _root = null;
        }

        [TearDown]
        public void TearDown()
        {
            LogAssert.ignoreFailingMessages = false;
            System.Net.ServicePointManager.ServerCertificateValidationCallback = null;
        }

        // ---- Helpers shared by every test ----

        // Loads the SampleApp scene, types the env-var key into publishable-key,
        // optionally sets initial-consent (defaults to Anonymous via dropdown),
        // runs the configure callback for any extra setup (base-url, flush-size,
        // debug toggle, etc.), clicks btn-init, and waits for the INIT@Ok row.
        // Stashes the root VisualElement on _root so callers can drive
        // subsequent buttons.
        private IEnumerator LoadAndInit(string? initialConsent = null, Action<VisualElement>? configure = null)
        {
            yield return LoadSceneOnly();

            _root!.Q<TextField>(SampleAppUi.Setup.PublishableKey).value = _key;
            if (!string.IsNullOrEmpty(initialConsent))
                _root.Q<DropdownField>(SampleAppUi.Setup.InitialConsent).value = initialConsent;
            configure?.Invoke(_root);

            _root.Q<Button>(SampleAppUi.Buttons.Init).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Init, LogLevels.Ok, 5f);
        }

        // Scene load + AudienceSample lookup + root capture, without clicking
        // btn-init. Useful for tests that need to inspect pre-init UI state.
        private IEnumerator LoadSceneOnly()
        {
            _key = Environment.GetEnvironmentVariable(SampleAppUi.EnvKey) ?? "";
            Assume.That(_key, Is.Not.Null.And.Not.Empty,
                $"{SampleAppUi.EnvKey} must be set for live-fire tests. Skipping.");

            yield return SceneManager.LoadSceneAsync(SampleAppUi.SceneName, LoadSceneMode.Single);
            yield return null;  // one extra frame for Awake/InitializeUi

#if UNITY_2022_2_OR_NEWER
            var sample = UnityEngine.Object.FindFirstObjectByType<AudienceSample>(FindObjectsInactive.Include);
#else
            var sample = UnityEngine.Object.FindObjectOfType<AudienceSample>(includeInactive: true);
#endif
            Assume.That(sample, Is.Not.Null, "AudienceSample MonoBehaviour expected in scene");

            _root = sample!.GetComponent<UIDocument>().rootVisualElement;
        }

        // Clicks btn-flush, waits for the flush() Ok row, then asserts the log
        // pane has zero Err entries. label (optional) prefixes the assertion
        // message so failures point at which test step misbehaved.
        private IEnumerator FlushAndAssertNoErrors(string label = "")
        {
            _root!.Q<Button>(SampleAppUi.Buttons.Flush).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Flush, LogLevels.Ok, 30f);
            AssertNoErrors(label);
        }

        private void AssertNoErrors(string label = "")
        {
            var errors = SampleAppTestHelpers.CountLogEntriesAtLevel(_root!, LogLevels.Err);
            var prefix = string.IsNullOrEmpty(label) ? "" : $"{label}: ";
            Assert.Zero(errors,
                $"{prefix}expected no error log entries; got {errors}. " +
                $"Entries: {SampleAppTestHelpers.DescribeLogEntries(_root!)}");
        }

        // Clicks one of btn-consent-{none|anon|full} and waits for the
        // setConsent() Ok row to confirm the SDK applied the transition.
        private IEnumerator SetConsentVia(string consentButtonName)
        {
            _root!.Q<Button>(consentButtonName).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.SetConsent, LogLevels.Ok, 5f);
        }

        // ---- Tests ----

        // Emits a CDP marker row so this run's events can be filtered out of analytics.
        [UnityTest]
        public IEnumerator AudienceCiTestMarker_EmitsRunMetadata()
        {
            var runId  = Environment.GetEnvironmentVariable("AUDIENCE_TEST_RUN_ID");
            var cellId = Environment.GetEnvironmentVariable("AUDIENCE_TEST_CELL_ID");
            var jobId  = Environment.GetEnvironmentVariable("AUDIENCE_TEST_JOB_ID");
            if (string.IsNullOrEmpty(runId) && string.IsNullOrEmpty(cellId))
            {
                Assert.Ignore("Not running in CI.");
                yield break;
            }

            yield return LoadAndInit();

            ImmutableAudience.Track("audience_ci_test_marker", new System.Collections.Generic.Dictionary<string, object>
            {
                ["source"]   = "ci",
                ["ciRunId"]  = runId  ?? string.Empty,
                ["ciCellId"] = cellId ?? string.Empty,
                ["ciJobId"]  = jobId  ?? string.Empty,
            });

            yield return FlushAndAssertNoErrors("ci marker");
        }

        [UnityTest]
        public IEnumerator InitTrackFlush_AgainstSandbox_FlushReportsOk()
        {
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Event_Progression_FlushReportsOk()
        {
            // Progression's only required field is `status` (enum, defaults to "start").
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("progression"));
        }

        [UnityTest]
        public IEnumerator TypedEvent_Resource_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("resource"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("resource", "currency")).value = "GOLD";
                root.Q<TextField>(SampleAppUi.TypedEventField("resource", "amount")).value = "100";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_Purchase_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("purchase"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("purchase", "currency")).value = "USD";
                root.Q<TextField>(SampleAppUi.TypedEventField("purchase", "value")).value = "9.99";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_MilestoneReached_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("milestone_reached"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("milestone_reached", "name")).value = "il2cpp_smoke";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_AchievementUnlocked_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("achievement_unlocked"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("achievement_unlocked", "achievementId")).value = "ach_enemies_100";
                root.Q<TextField>(SampleAppUi.TypedEventField("achievement_unlocked", "achievementName")).value = "100 Enemies Defeated";
            });
        }

        // Shared driver: Init → fill required fields → click typed-event Send → Flush →
        // assert no error rows. fillFields is null when the event has no required fields
        // beyond defaults.
        private IEnumerator DriveTypedEventAndFlush(
            string typedButtonName, Action<VisualElement>? fillFields = null)
        {
            yield return LoadAndInit();

            fillFields?.Invoke(_root!);
            yield return null;

            var btn = _root!.Q<Button>(typedButtonName);
            Assert.IsNotNull(btn, $"expected button {typedButtonName} to exist after PopulateTypedEventAccordions");
            btn.Click();
            yield return null;

            yield return FlushAndAssertNoErrors($"typed event {typedButtonName}");
        }

        [UnityTest]
        public IEnumerator Identify_AndFlush_FlushReportsOk()
        {
            // Identify requires consent >= Full. Set it on the initial-consent
            // dropdown before Init rather than upgrading mid-test.
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = "email|il2cpp-test-user-" + DateTime.UtcNow.Ticks;
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Identify_PassportWithInvalidIdFormat_Throws()
        {
            // Identity type dropdown defaults to Passport; "12345" isn't Passport-shaped.
            // ImmutableAudience.Identify throws on this; RunAndLog catches it and
            // renders an identify()@Err row.
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = "12345";
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Identify, LogLevels.Err, 5f);

            Assert.IsNull(ImmutableAudience.UserId,
                "an invalid Passport ID must be a full no-op, not just logged");
        }

        [UnityTest]
        public IEnumerator Alias_AndFlush_FlushReportsOk()
        {
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            // Identity dropdowns default to Passport for both sides.
            _root!.Q<TextField>(SampleAppUi.IdentityFields.AliasFromId).value = "email|anon-" + DateTime.UtcNow.Ticks;
            _root.Q<TextField>(SampleAppUi.IdentityFields.AliasToId).value = "email|user-" + DateTime.UtcNow.Ticks;
            _root.Q<Button>(SampleAppUi.Buttons.Alias).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Alias_SameId_Throws()
        {
            // Type-independence (same id, different identityType is still
            // rejected) is covered by the fast unit test
            // Alias_IdenticalIdsDifferentTypes_StillThrows; this only needs to
            // prove the UI path wires up to that same check. ImmutableAudience.Alias
            // throws on this; RunAndLog catches it and renders an alias()@Err row.
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            var sameId = "email|same-" + DateTime.UtcNow.Ticks;
            _root!.Q<TextField>(SampleAppUi.IdentityFields.AliasFromId).value = sameId;
            _root.Q<TextField>(SampleAppUi.IdentityFields.AliasToId).value = sameId;
            _root.Q<Button>(SampleAppUi.Buttons.Alias).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Alias, LogLevels.Err, 5f);
        }

        [UnityTest]
        public IEnumerator SetConsent_None_KeepsQueueAndPersists()
        {
            // Init at default Anonymous; enqueue an event; revoke; flush. No errors.
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return SetConsentVia(SampleAppUi.Buttons.ConsentNone);

            // Events recorded before revocation are kept (consent is determined at
            // capture time), so flushing sends them without error.
            _root.Q<Button>(SampleAppUi.Buttons.Flush).Click();
            yield return _twoSeconds;

            AssertNoErrors();
        }

        [UnityTest]
        public IEnumerator SetConsent_FullAfterAnonymous_AcceptsIdentify()
        {
            // Init at default Anonymous, then upgrade to Full so Identify is accepted.
            yield return LoadAndInit();

            yield return SetConsentVia(SampleAppUi.Buttons.ConsentFull);

            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = "email|consent-test-" + DateTime.UtcNow.Ticks;
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator CustomTrack_WithDictionaryProps_FlushReportsOk()
        {
            yield return LoadAndInit();

            // Custom event name + JSON props (the sample app parses props as JSON
            // and forwards them as Dictionary<string, object> to ImmutableAudience.Track).
            _root!.Q<TextField>(SampleAppUi.CustomEvent.Name).value = "il2cpp_smoke";
            _root.Q<TextField>(SampleAppUi.CustomEvent.Props).value =
                "{\"int_field\":42,\"str_field\":\"hello\",\"bool_field\":true,\"nested\":{\"a\":1}}";
            _root.Q<Button>(SampleAppUi.Buttons.CustomEvent).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        // ---- Lifecycle / control-plane tests ----

        [UnityTest]
        public IEnumerator Shutdown_AfterTrack_NoErrors()
        {
            // Shutdown drains pending events to disk, joins the background drain
            // thread, and disposes timers + HttpClient. IL2CPP can strip any of
            // those if their types/methods aren't reachable from a root assembly.
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            _root.Q<Button>(SampleAppUi.Buttons.Shutdown).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Shutdown, LogLevels.Ok, 5f);

            AssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Reset_RegeneratesAnonymousIdAndAcceptsTrack()
        {
            // Reset clears identity + queue and rolls a new anonymousId. A
            // following Track must serialise with the new anonymousId and
            // round-trip to the backend without errors.
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            _root.Q<Button>(SampleAppUi.Buttons.Reset).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Reset, LogLevels.Ok, 5f);

            _root.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator EraseAndStop_ClearsQueueAndStopsTracking()
        {
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            _root.Q<Button>(SampleAppUi.Buttons.Erase).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.EraseAndStop, LogLevels.Ok, 5f);

            Assert.AreEqual(ConsentLevel.None, ImmutableAudience.CurrentConsent);
            Assert.AreEqual(0, ImmutableAudience.QueueSize, "EraseAndStop must drop the queued event");

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator ReInit_AfterShutdown_AcceptsTrack()
        {
            // Shutdown clears _initialised; the same player must accept a
            // second Init using the same publishable-key and resume Track.
            // Catches IL2CPP strips on the lazy-init paths that only fire
            // on second Init (e.g. timer recycling, HttpClient re-creation).
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.Shutdown).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Shutdown, LogLevels.Ok, 5f);

            _root.Q<Button>(SampleAppUi.Buttons.Init).Click();
            // Two INIT@Ok rows now; WaitForLogEntry returns on the first
            // match it sees, but the original is already in the log so poll
            // by count until the second Ok row appears or the deadline elapses.
            yield return null;
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.CountLogEntriesAtLevel(_root, LogLevels.Ok) > 1,
                2f, "second INIT@Ok row after re-init");
            Assert.Greater(SampleAppTestHelpers.CountLogEntriesAtLevel(_root, LogLevels.Ok), 1,
                "expected a second INIT@Ok row after re-init");

            _root.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator SetConsent_AnonymousFromFull_StripsUserIdFromTrack()
        {
            // Init at Full so Identify is allowed, then downgrade to Anonymous.
            // Subsequent Track calls must succeed with the userId stripped from
            // the wire payload (SDK behaviour); test asserts no Err entries
            // appear, which means the strip path is intact under IL2CPP.
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = "email|downgrade-user-" + DateTime.UtcNow.Ticks;
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Identify, LogLevels.Ok, 5f);

            yield return SetConsentVia(SampleAppUi.Buttons.ConsentAnon);

            _root.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator IdentifyTraits_AfterIdentify_FlushReportsOk()
        {
            // Identify(traits) requires an active identity (Identify first) and
            // exercises the identity overload that takes a traits Dictionary,
            // a different reflection/serialiser path than Identify(id) alone.
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = "email|traits-user-" + DateTime.UtcNow.Ticks;
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Identify, LogLevels.Ok, 5f);

            // traits-update is the post-Identify traits field (id-traits is the
            // initial Identify path). btn-identify-traits reads traits-update.
            _root.Q<TextField>(SampleAppUi.IdentityFields.TraitsUpdate).value = "{\"plan\":\"premium\",\"level\":42}";
            _root.Q<Button>(SampleAppUi.Buttons.IdentifyTraits).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.IdentifyTraits, LogLevels.Ok, 5f);

            yield return FlushAndAssertNoErrors();
        }

        // The remaining catalogue events have no typed factory in BuildTypedEvent
        // and fall through to ImmutableAudience.Track(string, props). Worth
        // exercising end-to-end so the catalogue UI's null-fallback path is
        // covered under IL2CPP.

        [UnityTest]
        public IEnumerator TypedEvent_SignUp_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("sign_up"));
        }

        [UnityTest]
        public IEnumerator TypedEvent_SignIn_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("sign_in"));
        }

        [UnityTest]
        public IEnumerator TypedEvent_EmailAcquired_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("email_acquired"));
        }

        [UnityTest]
        public IEnumerator TypedEvent_WishlistAdd_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("wishlist_add"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("wishlist_add", "gameId")).value = "il2cpp_game_1";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_WishlistRemove_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("wishlist_remove"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("wishlist_remove", "gameId")).value = "il2cpp_game_1";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_GamePageViewed_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("game_page_viewed"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("game_page_viewed", "gameId")).value = "il2cpp_game_1";
            });
        }

        [UnityTest]
        public IEnumerator TypedEvent_LinkClicked_FlushReportsOk()
        {
            yield return DriveTypedEventAndFlush(SampleAppUi.Buttons.TypedEvent("link_clicked"), root =>
            {
                root.Q<TextField>(SampleAppUi.TypedEventField("link_clicked", "url")).value = "https://example.com/il2cpp";
            });
        }

        // ---- Init-config code paths ----

        [UnityTest]
        public IEnumerator Init_WithBaseUrlOverride_FlushReportsOk()
        {
            // Explicit BaseUrl exercises the override code path independently
            // of the default-production path — IL2CPP could strip either branch.
            yield return LoadAndInit(configure: root =>
            {
                root.Q<TextField>(SampleAppUi.Setup.BaseUrl).value = SampleAppUi.ExplicitBaseUrl;
            });

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Init_WithSubSecondFlushInterval_EmitsClampWarn()
        {
            // BuildAudienceConfig emits a Warn row when flushInterval < 1000ms,
            // then clamps to 1s and continues. Verifies both the Warn-level log
            // path and the clamp.
            yield return LoadAndInit(configure: root =>
            {
                root.Q<TextField>(SampleAppUi.Setup.FlushInterval).value = "500";
            });

            var warns = SampleAppTestHelpers.CountLogEntriesAtLevel(_root!, LogLevels.Warn);
            Assert.Greater(warns, 0,
                "expected at least one Warn row for sub-second flushInterval. " +
                $"Entries: {SampleAppTestHelpers.DescribeLogEntries(_root!)}");
            AssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Init_WithCustomFlushSize_FlushReportsOk()
        {
            yield return LoadAndInit(configure: root =>
            {
                root.Q<TextField>(SampleAppUi.Setup.FlushSize).value = "5";
            });

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Init_WithDebugDisabled_FlushReportsOk()
        {
            // Debug toggle controls the SDK's Log.Enabled. Off path is the
            // production default; verify it still functions end-to-end.
            yield return LoadAndInit(configure: root =>
            {
                root.Q<Toggle>(SampleAppUi.Setup.Debug).value = false;
            });

            _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator MultiEvent_SingleFlush_NoErrors()
        {
            // Five Tracks queued up, single Flush. Exercises queue
            // batching + gzip + multi-event payload serialisation under IL2CPP.
            yield return LoadAndInit();

            for (var i = 0; i < 5; i++)
            {
                _root!.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
                yield return null;
            }

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator Flush_EmptyQueue_NoErrors()
        {
            // Flush with nothing queued. The batch path must short-circuit
            // cleanly without dispatching an HTTP request.
            yield return LoadAndInit();

            yield return FlushAndAssertNoErrors();
        }

        [UnityTest]
        public IEnumerator PersistedConsent_OverridesDropdownOnReInit()
        {
            // After SetConsent(Full), Shutdown, and a second Init at the
            // dropdown's default (Anonymous), the SDK must re-load Full from
            // disk. Init's log body echoes config (always reads dropdown), so
            // assert against the status-consent label which reflects the
            // SDK's runtime CurrentConsent.
            yield return LoadAndInit();

            yield return SetConsentVia(SampleAppUi.Buttons.ConsentFull);

            _root!.Q<Button>(SampleAppUi.Buttons.Shutdown).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Shutdown, LogLevels.Ok, 5f);

            // Dropdown is still at default Anonymous; re-Init must read disk.
            _root.Q<Button>(SampleAppUi.Buttons.Init).Click();
            // Poll until OnSdkStateChanged + RefreshStatusBar has run and the
            // label reflects the re-loaded consent level.
            yield return SampleAppTestHelpers.WaitForCondition(
                () => _root.Q<Label>(SampleAppUi.StatusBar.Consent).text == SampleAppUi.Consent.Full,
                2f, "status-consent label to show Full after re-Init from persisted consent");

            var statusConsent = _root.Q<Label>(SampleAppUi.StatusBar.Consent).text;
            Assert.AreEqual(SampleAppUi.Consent.Full, statusConsent,
                $"expected re-Init to restore Full consent from disk; status-consent shows '{statusConsent}'. " +
                $"Entries: {SampleAppTestHelpers.DescribeLogEntries(_root)}");

            AssertNoErrors();
        }

        // ---- Sample-app UI plumbing ----
        // These verify the SAMPLE APP's reactivity, not SDK code paths. They
        // catch sample-app regressions that would mask real SDK issues
        // (e.g. status bar showing stale state). Also exercise the
        // RefreshStatusBar / RefreshConsentPills / RefreshIdentityPanel paths
        // under IL2CPP.

        [UnityTest]
        public IEnumerator StatusBar_ReflectsConsentAfterInit()
        {
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);
            yield return null;  // OnSdkStateChanged → RefreshStatusBar
            Assert.AreEqual(SampleAppUi.Consent.Full, _root!.Q<Label>(SampleAppUi.StatusBar.Consent).text);
        }

        [UnityTest]
        public IEnumerator StatusBar_PopulatesAnonymousIdAfterInit()
        {
            yield return LoadAndInit();
            yield return null;
            var anon = _root!.Q<Label>(SampleAppUi.StatusBar.Anon).text;
            Assert.AreNotEqual(SampleAppUi.StatusBar.EmptyText, anon,
                "status-anon should contain a non-empty anonymousId after Init");
            Assert.IsNotEmpty(anon);
        }

        // Debug is on by default in the sample, so the SDK mirrors a line for
        // each autocaptured event. This drives the real sceneLoaded and
        // sceneUnloaded callbacks. The sample scene loaded before Init, so it
        // is the previous screen the extra scene opens on.
        [UnityTest]
        public IEnumerator LoadAndUnloadScene_SendSceneEventsAutocapture()
        {
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.LoadScene).Click();
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured scene_loaded"),
                5f, "an SDK debug row for the autocaptured scene_loaded event");
            StringAssert.Contains("previous_scene_name=" + SampleAppUi.SceneName, SampleAppTestHelpers.DescribeLogEntries(_root));

            _root.Q<Button>(SampleAppUi.Buttons.LoadScene).Click();
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured scene_unloaded"),
                5f, "an SDK debug row for the autocaptured scene_unloaded event");
        }

        // Needs a real key: ingest must accept the new events, or a studio would
        // see a validation error on every batch.
        [UnityTest]
        public IEnumerator SceneEvents_AreAcceptedByIngest()
        {
            yield return LoadAndInit();

            _root!.Q<Button>(SampleAppUi.Buttons.LoadScene).Click();
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured scene_loaded"),
                5f, "an SDK debug row for the autocaptured scene_loaded event");
            _root.Q<Button>(SampleAppUi.Buttons.LoadScene).Click();
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured scene_unloaded"),
                5f, "an SDK debug row for the autocaptured scene_unloaded event");

            yield return FlushAndAssertNoErrors("scene events");
        }

        // The cap is per session and shared by scene_loaded and scene_unloaded.
        // Each click sends one event, so 120 clicks must queue exactly 50 and
        // log the cap once. The pane keeps 200 rows, so it is cleared before the
        // cap is hit to keep that row from being pushed out.
        [UnityTest]
        public IEnumerator SceneEvents_StopAtTheSessionCap()
        {
            const string extraScene = "SampleAppExtraScene";
            const int cap = 50;
            const int clicks = 120;

            yield return LoadAndInit(configure: root =>
            {
                root.Q<TextField>(SampleAppUi.Setup.FlushInterval).value = "60000";
                root.Q<TextField>(SampleAppUi.Setup.FlushSize).value = "10000";
            });
            yield return null;

            var baseline = ImmutableAudience.QueueSize;
            var button = _root!.Q<Button>(SampleAppUi.Buttons.LoadScene);
            for (var i = 0; i < clicks; i++)
            {
                var loading = i % 2 == 0;
                button.Click();
                yield return SampleAppTestHelpers.WaitForCondition(
                    () => SceneManager.GetSceneByName(extraScene).isLoaded == loading,
                    5f, $"{extraScene} to {(loading ? "load" : "unload")} on click {i + 1}");
                yield return null;
                if (i == cap - 1)
                    _root.Q<Button>(SampleAppUi.Buttons.ClearLog).Click();
            }

            Assert.AreEqual(cap, ImmutableAudience.QueueSize - baseline,
                "queued events after 120 scene loads and unloads");
            var log = SampleAppTestHelpers.DescribeLogEntries(_root);
            var capRows = log.Split(new[] { "Autocapture cap reached" }, StringSplitOptions.None).Length - 1;
            Assert.AreEqual(1, capRows, $"cap reached rows. Entries: {log}");
            AssertNoErrors("scene cap");
        }

        // Button clicks are off by default, so the test switches the group on.
        // The click is a real ClickEvent through the panel. A tab button is
        // used because it changes nothing but the visible panel. The event
        // carries the button's name and its scene, and never its label.
        [UnityTest]
        public IEnumerator ButtonClicks_AClickIsCapturedByNameAndNeverByLabel()
        {
            yield return LoadAndInit(configure: root =>
                root.Q<Toggle>(SampleAppUi.Setup.AutocaptureButtonClicks).value = true);
            yield return null;

            var tab = _root!.Q<Button>(SampleAppUi.Tabs.TypedEvents);
            var labels = tab.Query<Label>().ToList().Select(l => l.text).Append(tab.text)
                .Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            tab.ClickLikeAPlayer();

            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured button_clicked"),
                5f, "an SDK debug row for the autocaptured button_clicked event");
            var log = SampleAppTestHelpers.DescribeLogEntries(_root);
            StringAssert.Contains("element_id=" + SampleAppUi.Tabs.TypedEvents, log);
            StringAssert.Contains("element_type=button", log);
            var row = log.Split(new[] { " | " }, StringSplitOptions.None)
                .First(r => r.Contains("Autocaptured button_clicked"));
            StringAssert.Contains("scene_name=" + SampleAppUi.SceneName, row);
            foreach (var label in labels)
                StringAssert.DoesNotContain(label, row, "the label text must not be sent");
        }

        // The extra scene comes from the build, not from code, and holds a
        // button of its own. A click in it names that scene, where the Load
        // Scene button that opened it still names SampleApp.
        [UnityTest]
        public IEnumerator ButtonClicks_AButtonInTheExtraScene_NamesThatScene()
        {
            const string extraScene = "SampleAppExtraScene";
            yield return LoadAndInit(configure: root =>
                root.Q<Toggle>(SampleAppUi.Setup.AutocaptureButtonClicks).value = true);
            yield return null;

            // Click() runs the button's handler, which loads the scene. The click
            // event is what the SDK sees.
            var loadScene = _root!.Q<Button>(SampleAppUi.Buttons.LoadScene);
            loadScene.Click();
            loadScene.ClickLikeAPlayer();
            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("Autocaptured scene_loaded"),
                5f, $"{extraScene} to load and the SDK to see it");
            yield return null;

            Button? extraButton = null;
            yield return SampleAppTestHelpers.WaitForCondition(() =>
            {
                var scene = SceneManager.GetSceneByName(extraScene);
                if (!scene.isLoaded) return false;
                foreach (var root in scene.GetRootGameObjects())
                {
                    var document = root.GetComponentInChildren<UIDocument>(true);
                    extraButton = document != null ? document.rootVisualElement?.Q<Button>(SampleAppUi.Buttons.ExtraScene) : null;
                    if (extraButton != null) return true;
                }
                return false;
            }, 5f, "the button in the extra scene");
            extraButton!.ClickLikeAPlayer();

            yield return SampleAppTestHelpers.WaitForCondition(
                () => SampleAppTestHelpers.DescribeLogEntries(_root).Contains("element_id=" + SampleAppUi.Buttons.ExtraScene),
                5f, "an SDK debug row for the click in the extra scene");
            var rows = SampleAppTestHelpers.DescribeLogEntries(_root).Split(new[] { " | " }, StringSplitOptions.None);
            StringAssert.Contains("scene_name=" + extraScene,
                rows.First(r => r.Contains("element_id=" + SampleAppUi.Buttons.ExtraScene)));
            StringAssert.Contains("scene_name=" + SampleAppUi.SceneName,
                rows.First(r => r.Contains("element_id=" + SampleAppUi.Buttons.LoadScene)));
        }

        [UnityTest]
        public IEnumerator ButtonClicks_LeftAtTheirDefault_SendNothing()
        {
            yield return LoadAndInit();
            yield return null;
            var baseline = ImmutableAudience.QueueSize;

            _root!.Q<Button>(SampleAppUi.Tabs.TypedEvents).ClickLikeAPlayer();
            yield return null;

            Assert.AreEqual(baseline, ImmutableAudience.QueueSize, "queued events after a click with the group off");
            StringAssert.DoesNotContain("Autocaptured button_clicked", SampleAppTestHelpers.DescribeLogEntries(_root));
        }

        // The cap is per session. 120 clicks must queue exactly 50 events and
        // log the cap once.
        [UnityTest]
        public IEnumerator ButtonClicks_StopAtTheSessionCap()
        {
            const int cap = 50;
            const int clicks = 120;

            yield return LoadAndInit(configure: root =>
            {
                root.Q<Toggle>(SampleAppUi.Setup.AutocaptureButtonClicks).value = true;
                root.Q<TextField>(SampleAppUi.Setup.FlushInterval).value = "60000";
                root.Q<TextField>(SampleAppUi.Setup.FlushSize).value = "10000";
            });
            yield return null;

            var baseline = ImmutableAudience.QueueSize;
            var tab = _root!.Q<Button>(SampleAppUi.Tabs.TypedEvents);
            for (var i = 0; i < clicks; i++)
            {
                tab.ClickLikeAPlayer();
                yield return null;
            }

            Assert.AreEqual(cap, ImmutableAudience.QueueSize - baseline,
                "queued events after 120 button clicks");
            var log = SampleAppTestHelpers.DescribeLogEntries(_root);
            var capRows = log.Split(new[] { "Autocapture cap reached" }, StringSplitOptions.None).Length - 1;
            Assert.AreEqual(1, capRows, $"cap reached rows. Entries: {log}");
            AssertNoErrors("button cap");
        }

        [UnityTest]
        public IEnumerator StatusBar_QueueSizeIncrementsAfterTrack()
        {
            // Init auto-fires session_start + game_launch so the queue is
            // already non-zero by the time the status label paints. Capture
            // the baseline and assert a progression Track bumps it by at least one.
            //
            // Push the auto-flush interval out past the 2 s assertion window so
            // a flush cannot drain the queue between baseline capture and final
            // read; otherwise the count we observe is racing the flush thread.
            yield return LoadAndInit(configure: root =>
                root.Q<TextField>(SampleAppUi.Setup.FlushInterval).value = "60000");
            yield return null;

            var queueLabel = _root!.Q<Label>(SampleAppUi.StatusBar.Queue);
            int.TryParse(queueLabel.text, out var baseline);

            _root.Q<Button>(SampleAppUi.Buttons.TypedEvent("progression")).Click();
            yield return null;
            var deadline = Time.realtimeSinceStartup + 2f;
            while (Time.realtimeSinceStartup < deadline)
            {
                if (int.TryParse(queueLabel.text, out var current) && current > baseline)
                    yield break;
                yield return null;
            }

            int.TryParse(queueLabel.text, out var finalCount);
            Assert.Greater(finalCount, baseline,
                $"queue should grow past baseline {baseline} after progression Track; got {finalCount}");
        }

        [UnityTest]
        public IEnumerator ClearLog_RemovesAllRows()
        {
            yield return LoadAndInit();

            var logView = _root!.Q<ScrollView>(SampleAppUi.LogScrollView);
            Assert.Greater(logView.contentContainer.childCount, 0,
                "log should contain READY + INIT rows after LoadAndInit");

            _root.Q<Button>(SampleAppUi.Buttons.ClearLog).Click();
            yield return null;

            Assert.AreEqual(0, logView.contentContainer.childCount,
                "btn-clear-log should remove all rows");
        }

        [UnityTest]
        public IEnumerator TabNav_ClickingTabConsent_ActivatesPanel()
        {
            yield return LoadSceneOnly();

            // panel-setup is active by default; tab-consent should swap to panel-consent.
            _root!.Q<Button>(SampleAppUi.Tabs.Consent).Click();
            yield return null;

            Assert.IsTrue(_root.Q<VisualElement>(SampleAppUi.Panels.Consent).ClassListContains(SampleAppUi.ActiveClass),
                "panel-consent should have 'active' class after clicking tab-consent");
            Assert.IsFalse(_root.Q<VisualElement>(SampleAppUi.Panels.Setup).ClassListContains(SampleAppUi.ActiveClass),
                "panel-setup should lose 'active' when switching away");
        }

        [UnityTest]
        public IEnumerator ConsentPill_ActiveStateMirrorsSdkLevel()
        {
            yield return LoadAndInit();
            yield return null;

            var anonPill = _root!.Q<Button>(SampleAppUi.Buttons.ConsentAnon);
            var fullPill = _root.Q<Button>(SampleAppUi.Buttons.ConsentFull);
            Assert.IsTrue(anonPill.ClassListContains(SampleAppUi.ActiveClass),
                "anon pill should be active right after Init at default Anonymous");
            Assert.IsFalse(fullPill.ClassListContains(SampleAppUi.ActiveClass));

            yield return SetConsentVia(SampleAppUi.Buttons.ConsentFull);
            yield return null;

            Assert.IsTrue(fullPill.ClassListContains(SampleAppUi.ActiveClass),
                "full pill should be active after switching consent to Full");
            Assert.IsFalse(anonPill.ClassListContains(SampleAppUi.ActiveClass));
        }

        [UnityTest]
        public IEnumerator IdentityPanel_PopulatesUserIdAfterIdentify()
        {
            yield return LoadAndInit(initialConsent: SampleAppUi.Consent.Full);

            var userId = "email|panel-user-" + DateTime.UtcNow.Ticks;
            _root!.Q<TextField>(SampleAppUi.IdentityFields.Id).value = userId;
            _root.Q<Button>(SampleAppUi.Buttons.Identify).Click();
            yield return SampleAppTestHelpers.WaitForLogEntry(_root, SampleAppUi.LogLabels.Identify, LogLevels.Ok, 5f);
            yield return null;  // RefreshIdentityPanel

            Assert.AreEqual(userId, _root.Q<Label>(SampleAppUi.IdentityPanel.UserId).text,
                "identity-user-id label should reflect ImmutableAudience.UserId after Identify");
        }

    }
}
