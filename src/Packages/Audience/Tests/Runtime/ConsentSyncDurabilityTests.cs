using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Immutable.Audience.Tests
{
    // A consent call is saved to disk before it is sent and kept until the backend
    // answers 2xx. The call/response basics live in ConsentSyncTests.
    [TestFixture]
    internal class ConsentSyncDurabilityTests
    {
        private const string Key = "pk_imapik-test-key1";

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
            ImmutableAudience.ResetState();
            Identity.Reset(_testDir);
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }

        [Test]
        public void Call_IsOnDiskWhileTheRequestIsInFlight_AndRemovedOn2xx()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var filesWhenSent = -1;
            var handler = new Handler
            {
                Respond = async (n, ct) =>
                {
                    filesWhenSent = ConsentFiles().Length;
                    await release.Task.ConfigureAwait(false);
                    return Reply(HttpStatusCode.NoContent);
                },
            };
            ImmutableAudience.Init(MakeConfig(handler));

            ImmutableAudience.SetConsent(ConsentLevel.Full);
            WaitUntil(() => filesWhenSent >= 0, "the PUT");

            Assert.AreEqual(1, filesWhenSent, "the file must exist by the time the request is made");
            var files = ConsentFiles();
            Assert.AreEqual(1, files.Length, "the call must be on disk before the backend has answered");
            Assert.AreEqual(handler.Bodies()[0], File.ReadAllText(files[0]),
                "the file holds exactly the request body");

            var request = handler.Requests[0];
            Assert.AreEqual(HttpMethod.Put, request.Method);
            Assert.AreEqual(Constants.ConsentUrl(), request.Url);
            Assert.AreEqual(Key, request.PublishableKey);
            Assert.AreEqual("application/json", request.ContentType);

            release.SetResult(true);
            WaitUntil(() => ConsentFiles().Length == 0, "the file to be removed after a 2xx");
            Assert.AreEqual(1, handler.Count);
        }

        [Test]
        public void FailedCall_StaysOnDisk_AndALaterAttemptSendsIt()
        {
            // No Retry-After: this goes through the default backoff, about one second.
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Handler
            {
                Respond = async (n, ct) =>
                {
                    if (n == 1) return Reply(HttpStatusCode.ServiceUnavailable);
                    await release.Task.ConfigureAwait(false);
                    return Reply(HttpStatusCode.NoContent);
                },
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            WaitUntil(() => handler.Count >= 1, "the first PUT");
            WaitUntil(() => errors.Count >= 1, "the failure report");
            Assert.AreEqual(1, ConsentFiles().Length, "a failed call must stay on disk");

            WaitUntil(() => handler.Count == 2, "the retry", seconds: 6);
            Assert.AreEqual(1, ConsentFiles().Length, "still on disk until the backend answers 2xx");
            release.SetResult(true);
            WaitUntil(() => ConsentFiles().Length == 0, "the file to be removed after the retry");

            Assert.AreEqual(handler.Bodies()[0], handler.Bodies()[1], "the retry sends the same call");
            Assert.AreEqual(1, errors.Count, "reported once per call, not on every retry");
            StringAssert.Contains("503", errors.Messages[0]);
            StringAssert.Contains("will retry", errors.Messages[0]);
        }

        [TestCase(HttpStatusCode.RequestTimeout)]
        [TestCase(HttpStatusCode.InternalServerError)]
        [TestCase(HttpStatusCode.BadGateway)]
        [TestCase(HttpStatusCode.ServiceUnavailable)]
        [TestCase((HttpStatusCode)429)]
        public void RetryableStatus_KeepsTheCall(HttpStatusCode status)
        {
            var handler = new Handler { Respond = (n, ct) => Task.FromResult(Reply(status, retryAfterSeconds: 3600)) };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);
            WaitUntil(() => handler.Count == 1, "the PUT");
            if ((int)status == 429)
            {
                Thread.Sleep(100);
                Assert.AreEqual(0, errors.Count, "a 429 is not reported on the first try");
            }
            else
            {
                WaitUntil(() => errors.Count == 1, "the failure report");
            }

            Assert.AreEqual(1, ConsentFiles().Length);
            Assert.AreEqual(1, handler.Count, "Retry-After holds the next try back");
        }

        [Test]
        public void RepeatedFailures_AreReportedOnce_AndTheCallIsDeliveredWhenTheBackendRecovers()
        {
            var handler = new Handler
            {
                Respond = (n, ct) => Task.FromResult(n <= 3
                    ? Reply(HttpStatusCode.InternalServerError, retryAfterSeconds: 0)
                    : Reply(HttpStatusCode.NoContent)),
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            WaitUntil(() => handler.Count == 4 && ConsentFiles().Length == 0, "the fourth try to deliver");
            Assert.AreEqual(1, errors.Count, "three failures, one report");
        }

        [Test]
        public void NetworkError_KeepsTheCall_AndReportsOnce()
        {
            var handler = new Handler { Respond = (n, ct) => throw new HttpRequestException("offline") };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.None);
            WaitUntil(() => errors.Count == 1, "the failure report");

            Assert.AreEqual(1, ConsentFiles().Length);
            StringAssert.Contains("offline", errors.Messages[0]);
            StringAssert.Contains("will retry", errors.Messages[0]);
        }

        [Test]
        public void NetworkError_IsRetried_AndTheCallIsDelivered()
        {
            var handler = new Handler
            {
                Respond = (n, ct) =>
                {
                    if (n == 1) throw new HttpRequestException("offline");
                    return Task.FromResult(Reply(HttpStatusCode.NoContent));
                },
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.None);

            WaitUntil(() => handler.Count == 2 && ConsentFiles().Length == 0, "the retry to deliver", seconds: 6);
            Assert.AreEqual(handler.Bodies()[0], handler.Bodies()[1]);
            Assert.AreEqual(1, errors.Count);
        }

        [Test]
        public void ClientTimeout_IsRetried_NotTakenForShutdown()
        {
            // A timeout throws the cancellation type with Shutdown's token still clear.
            var handler = new Handler
            {
                Respond = (n, ct) =>
                {
                    if (n == 1) throw new TaskCanceledException("timed out");
                    return Task.FromResult(Reply(HttpStatusCode.NoContent));
                },
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            WaitUntil(() => handler.Count == 2 && ConsentFiles().Length == 0, "the retry to deliver", seconds: 6);
            Assert.AreEqual(1, errors.Count, "reported once");
        }

        [TestCase(HttpStatusCode.BadRequest)]
        [TestCase(HttpStatusCode.Unauthorized)]
        [TestCase(HttpStatusCode.Forbidden)]
        [TestCase(HttpStatusCode.NotFound)]
        [TestCase(HttpStatusCode.RequestEntityTooLarge)]
        [TestCase((HttpStatusCode)422)]
        public void RejectedCall_IsDroppedAndReported_AndTheNextOneStillGoes(HttpStatusCode status)
        {
            var handler = new Handler
            {
                Respond = (n, ct) => Task.FromResult(Reply(n == 1 ? status : HttpStatusCode.NoContent)),
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);
            ImmutableAudience.SetConsent(ConsentLevel.None);

            WaitUntil(() => handler.Count == 2 && ConsentFiles().Length == 0, "both calls to settle");
            Assert.AreEqual(new[] { "full", "none" }, handler.Statuses(),
                "the rejected call is not retried; the one behind it is sent");
            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(((int)status).ToString(), errors.Messages[0]);
            StringAssert.Contains("not retried", errors.Messages[0]);
        }

        [Test]
        public void RateLimited_HonoursRetryAfter_ReportsAfterTheFourthTry_AndKeepsTrying()
        {
            var handler = new Handler
            {
                // The fourth answer holds the fifth try back, so the counts below are not a race.
                Respond = (n, ct) => Task.FromResult(n <= 4
                    ? Reply((HttpStatusCode)429, retryAfterSeconds: n < 4 ? 0 : 2)
                    : Reply(HttpStatusCode.NoContent)),
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(handler, errors));

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            WaitUntil(() => errors.Count == 1, "the report after four 429s");
            StringAssert.Contains("429", errors.Messages[0]);
            Assert.AreEqual(4, handler.Count, "four tries before the report");
            Assert.AreEqual(1, ConsentFiles().Length, "the call is no longer dropped after the fourth 429");

            WaitUntil(() => handler.Count == 5 && ConsentFiles().Length == 0, "the fifth try to deliver", seconds: 6);
            Assert.AreEqual(1, errors.Count);
        }

        [Test]
        public void RetryDelay_FollowsTheRetryPolicy()
        {
            // 1 s doubling to 5 min, plus or minus 25 percent.
            Assert.AreEqual(1.0, Delay(1, null, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(2.0, Delay(2, null, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(4.0, Delay(3, null, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(300.0, Delay(10, null, 0.5).TotalSeconds, 1e-9, "capped at five minutes");
            Assert.AreEqual(300.0, Delay(500, null, 0.5).TotalSeconds, 1e-9, "no overflow on a long outage");
            Assert.AreEqual(0.75, Delay(1, null, 0.0).TotalSeconds, 1e-9);
            Assert.AreEqual(1.25, Delay(1, null, 1.0).TotalSeconds, 1e-9);
            Assert.AreEqual(1.25, Delay(1, null, 7.0).TotalSeconds, 1e-9, "jitter is clamped");

            // Retry-After wins, capped at one hour.
            Assert.AreEqual(7.0, Delay(1, TimeSpan.FromSeconds(7), 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(0.0, Delay(1, TimeSpan.Zero, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(3600.0, Delay(1, TimeSpan.FromDays(10), 0.5).TotalSeconds, 1e-9);

            // From the fourth try a Retry-After of 0 is not a tight loop.
            Assert.AreEqual(0.0, Delay(3, TimeSpan.Zero, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(1.0, Delay(4, TimeSpan.Zero, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(1.0, Delay(40, TimeSpan.Zero, 0.5).TotalSeconds, 1e-9);
            Assert.AreEqual(30.0, Delay(4, TimeSpan.FromSeconds(30), 0.5).TotalSeconds, 1e-9);
        }

        [Test]
        public void IsRetryable_MatchesTheUnrealPolicy()
        {
            foreach (var status in new[] { 0, 408, 429, 500, 501, 502, 503, 504, 599 })
                Assert.IsTrue(ConsentSyncQueue.IsRetryable(status), status.ToString());
            foreach (var status in new[] { 301, 400, 401, 403, 404, 409, 410, 413, 422, 451 })
                Assert.IsFalse(ConsentSyncQueue.IsRetryable(status), status.ToString());
        }

        [Test]
        public void Restart_ResumesAPendingCall_AtInit()
        {
            // An opt-out made while offline.
            var offline = new Handler { Respond = (n, ct) => throw new HttpRequestException("offline") };
            ImmutableAudience.Init(MakeConfig(offline));
            ImmutableAudience.SetConsent(ConsentLevel.None);
            WaitUntil(() => offline.Count == 1, "the first attempt");
            ImmutableAudience.Shutdown();
            Assert.AreEqual(1, ConsentFiles().Length, "the call survives Shutdown");

            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));

            WaitUntil(() => online.Count == 1, "the resumed PUT");
            WaitUntil(() => ConsentFiles().Length == 0, "the file to be removed");
            Assert.AreEqual(offline.Bodies()[0], online.Bodies()[0], "the same call, with the same anonymousId");
            Assert.AreEqual("none", online.Statuses()[0]);
        }

        [Test]
        public void TwoPendingCalls_AreSentOldestFirst_OneAtATime()
        {
            var stuck = new Handler
            {
                Respond = (n, ct) => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 3600)),
            };
            ImmutableAudience.Init(MakeConfig(stuck));
            ImmutableAudience.SetConsent(ConsentLevel.Full);
            ImmutableAudience.SetConsent(ConsentLevel.None);
            WaitUntil(() => stuck.Count == 1, "the first attempt");
            Thread.Sleep(200);
            Assert.AreEqual(1, stuck.Count, "the second call waits behind the first");
            ImmutableAudience.Shutdown();

            var files = ConsentFiles();
            Assert.AreEqual(2, files.Length);
            Assert.AreEqual(new[] { "full", "none" }, files.Select(StatusOf).ToArray(), "file names sort oldest first");

            var firstReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var online = new Handler
            {
                Respond = async (n, ct) =>
                {
                    if (n == 1) await firstReply.Task.ConfigureAwait(false);
                    return Reply(HttpStatusCode.NoContent);
                },
            };
            ImmutableAudience.Init(MakeConfig(online));

            WaitUntil(() => online.Count == 1, "the oldest call");
            Thread.Sleep(200);
            Assert.AreEqual(1, online.Count, "the newer call is not sent while the older one is in flight");
            firstReply.SetResult(true);

            WaitUntil(() => online.Count == 2 && ConsentFiles().Length == 0, "both calls to settle");
            Assert.AreEqual(new[] { "full", "none" }, online.Statuses(), "the backend ends on the latest choice");
            Assert.AreEqual(1, online.MaxInFlight);
        }

        [Test]
        public void ShutdownDuringARequest_KeepsTheFile_ReportsNothing_AndTheNextInitSendsIt()
        {
            var hung = new Handler
            {
                Respond = async (n, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return Reply(HttpStatusCode.NoContent);
                },
            };
            var errors = new Errors();
            ImmutableAudience.Init(MakeConfig(hung, errors));
            ImmutableAudience.SetConsent(ConsentLevel.Full);
            WaitUntil(() => hung.Count == 1, "the request to be in flight");

            ImmutableAudience.Shutdown();

            Assert.AreEqual(1, ConsentFiles().Length, "an interrupted call must stay for the next launch");
            Assert.AreEqual(0, errors.Count, "a cancelled request is not a failure");

            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));
            WaitUntil(() => online.Count == 1 && ConsentFiles().Length == 0, "the next launch to deliver it");
            Assert.AreEqual("full", online.Statuses()[0]);
        }

        [Test]
        public void CallAddedAfterShutdownCancelled_IsWrittenButNotSent()
        {
            var handler = new Handler();
            using var client = new HttpClient(handler, disposeHandler: false);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var queue = new ConsentSyncQueue(_testDir, client, Constants.ConsentUrl(), Key, (c, m) => { }, cts.Token);

            queue.Add(CallBody("none"));
            queue.Resume();

            Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(2)));
            Assert.AreEqual(0, handler.Count);
            Assert.AreEqual(1, ConsentFiles().Length, "a SetConsent that lost the race with Shutdown still leaves its call");
        }

        [Test]
        public void PumpSendsNothingMoreOnceShutdownHasCancelled()
        {
            using var cts = new CancellationTokenSource();
            var firstAnswer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Handler
            {
                Respond = async (n, ct) =>
                {
                    await firstAnswer.Task.ConfigureAwait(false);
                    cts.Cancel();
                    return Reply(HttpStatusCode.NoContent);
                },
            };
            using var client = new HttpClient(handler, disposeHandler: false);
            var queue = new ConsentSyncQueue(_testDir, client, Constants.ConsentUrl(), Key, (c, m) => { }, cts.Token);

            queue.Add(CallBody("full"));
            WaitUntil(() => handler.Count == 1, "the first request");
            queue.Add(CallBody("none"));
            firstAnswer.SetResult(true);

            Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(1, handler.Count, "the second call must wait for the next launch");
            Assert.GreaterOrEqual(ConsentFiles().Length, 1, "the unsent call stays on disk");
        }

        [Test]
        public void CallAddedBeforeTheFolderIsRead_StillGoesAfterEarlierFiles()
        {
            Seed(DateTime.UtcNow.AddMinutes(-5).Ticks, "earlier", CallBody("none"));
            var handler = new Handler();
            using var client = new HttpClient(handler, disposeHandler: false);
            var queue = new ConsentSyncQueue(
                _testDir, client, Constants.ConsentUrl(), Key, (c, m) => { }, CancellationToken.None);

            queue.Add(CallBody("full"));

            WaitUntil(() => handler.Count == 2 && ConsentFiles().Length == 0, "both calls to be delivered");
            Assert.AreEqual(new[] { "none", "full" }, handler.Statuses());
        }

        [Test]
        public void ConcurrentSetConsentAndShutdown_DoesNotHang_AndLeavesOnlyValidFiles()
        {
            var statuses = new[] { ConsentLevel.None, ConsentLevel.Anonymous, ConsentLevel.Full };
            for (var round = 0; round < 12; round++)
            {
                var stuck = new Handler
                {
                    Respond = (n, ct) => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 3600)),
                };
                ImmutableAudience.Init(MakeConfig(stuck));

                var stop = false;
                var togglers = Enumerable.Range(0, 3).Select(t => Task.Factory.StartNew(() =>
                {
                    var i = t;
                    while (!Volatile.Read(ref stop))
                        ImmutableAudience.SetConsent(statuses[i++ % statuses.Length]);
                }, TaskCreationOptions.LongRunning)).ToArray();

                Thread.Sleep(15);
                ImmutableAudience.Shutdown();
                Volatile.Write(ref stop, true);
                Assert.IsTrue(Task.WaitAll(togglers, TimeSpan.FromSeconds(10)), "a SetConsent caller hung");
            }

            var left = ConsentFiles();
            foreach (var file in left)
                Assert.IsNotNull(StatusOf(file), "every file left behind is a complete call");

            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));
            WaitUntil(() => ConsentFiles().Length == 0, "the next launch to drain every pending call", seconds: 10);
            Assert.AreEqual(left.Length, online.Count, "one PUT per file");
            Assert.IsTrue(online.Statuses().All(s => s == "none" || s == "anonymous" || s == "full"));
        }

        [Test]
        public void ResetAndLaterConsentChanges_DoNotDeletePendingCalls()
        {
            var stuck = new Handler
            {
                Respond = (n, ct) => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 3600)),
            };
            ImmutableAudience.Init(MakeConfig(stuck));
            ImmutableAudience.SetConsent(ConsentLevel.None);
            WaitUntil(() => stuck.Count == 1, "the first attempt");
            Assert.AreEqual(1, ConsentFiles().Length);

            ImmutableAudience.Reset();
            Assert.AreEqual(1, ConsentFiles().Length, "Reset purges the event queue, not the consent calls");

            ImmutableAudience.SetConsent(ConsentLevel.Full);
            Assert.AreEqual(2, ConsentFiles().Length, "a later SetConsent adds to the pending calls");
            Assert.AreEqual(new[] { "none", "full" }, ConsentFiles().Select(StatusOf).ToArray());
        }

        [Test]
        public void NewCall_SortsAfterAnEarlierFile_EvenIfTheClockMovedBack()
        {
            // A file stamped in the future, as if the device clock had been set back since.
            Seed(DateTime.UtcNow.AddDays(1).Ticks, "future", CallBody("none"));
            var stuck = new Handler
            {
                Respond = (n, ct) => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 3600)),
            };
            ImmutableAudience.Init(MakeConfig(stuck));
            WaitUntil(() => stuck.Count == 1, "the old call to be tried");

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            Assert.AreEqual(new[] { "none", "full" }, ConsentFiles().Select(StatusOf).ToArray(),
                "the order on disk is the order sent");
        }

        [Test]
        public void CorruptFiles_AreDropped_AndDoNotBlockTheValidOne()
        {
            var now = DateTime.UtcNow.Ticks;
            Seed(now - 50, "a", "not json at all");
            Seed(now - 40, "b", "{\"source\":\"UnitySDK\"}");
            Seed(now - 30, "c", new string((char)0xFFFD, 8));
            Seed(now - 20, "d", CallBody("none"));
            Seed(now - 10, "e", "{\"status\":\"fu");
            Seed(now - 5, "f", "{\"status\":\"maybe\"}");
            File.WriteAllText(Path.Combine(ConsentDir(), "leftover.json.tmp"), "{\"status\":\"full\"}");

            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));

            WaitUntil(() => online.Count == 1 && ConsentFiles().Length == 0, "the valid call to be delivered");
            Assert.AreEqual(new[] { "none" }, online.Statuses());
            Assert.AreEqual(0, Directory.GetFiles(ConsentDir()).Length, "corrupt and leftover files are removed");
        }

        [Test]
        public void StaleFile_IsDropped_AtInit()
        {
            var old = DateTime.UtcNow.AddDays(-31).Ticks;
            var nearlyOld = DateTime.UtcNow.AddDays(-29).Ticks;
            var recent = DateTime.UtcNow.AddDays(-1).Ticks;
            Seed(old, "old", CallBody("full"));
            Seed(nearlyOld, "nearly", CallBody("anonymous"));
            Seed(recent, "recent", CallBody("none"));

            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));

            WaitUntil(() => online.Count == 2 && ConsentFiles().Length == 0, "the two newer calls to be delivered");
            Assert.AreEqual(new[] { "anonymous", "none" }, online.Statuses(), "31 days is dropped, 29 days is kept");
        }

        [Test]
        public void UnwritableFolder_StillSendsTheCallInThisRun()
        {
            var online = new Handler();
            ImmutableAudience.Init(MakeConfig(online));
            // A file where the folder should be: the write fails, the send must not.
            File.WriteAllText(AudiencePaths.ConsentSyncDir(_testDir), "in the way");

            ImmutableAudience.SetConsent(ConsentLevel.Full);

            WaitUntil(() => online.Count == 1, "the PUT");
            Assert.AreEqual("full", online.Statuses()[0]);
        }

        // A call the backend is done with, whose file cannot be deleted, must not hold back the newer ones.

        // Delivers one call (the backend answers `answer`) and leaves its file undeletable, as a virus scanner
        // would. Returns the file. Undo with TestDefaults.AllowDelete.
        private string LeaveAHandledCallStuck(HttpStatusCode answer, string status = "full")
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Handler
            {
                Respond = async (n, ct) =>
                {
                    await release.Task.ConfigureAwait(false);
                    return Reply(answer);
                },
            };
            using var client = new HttpClient(handler, disposeHandler: false);
            var queue = NewQueue(client);
            queue.Add(CallBody(status));
            WaitUntil(() => handler.Count == 1, "the PUT");
            var stuck = ConsentFiles().Single();
            TestDefaults.BlockDelete(stuck);
            release.SetResult(true);
            Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(File.Exists(stuck), "precondition: the file could not be deleted");
            return stuck;
        }

        private static int EraseFailures(List<AudienceError> raised)
        {
            lock (raised) return raised.Count(e => e.Code == AudienceErrorCode.EraseFailed);
        }

        private AudienceConfig MakeConfigCollecting(Handler handler, List<AudienceError> raised)
        {
            var config = MakeConfig(handler);
            config.OnError = e => { lock (raised) raised.Add(e); };
            return config;
        }

        [TestCase(HttpStatusCode.NoContent)]
        [TestCase(HttpStatusCode.BadRequest)]
        public void HandledCall_WithAStuckFile_DoesNotHoldBackTheNextCall(HttpStatusCode firstAnswer)
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var online = new Handler
            {
                Respond = async (n, ct) =>
                {
                    if (n == 1) await release.Task.ConfigureAwait(false);
                    return Reply(n == 1 ? firstAnswer : HttpStatusCode.NoContent);
                },
            };
            using var client = new HttpClient(online, disposeHandler: false);
            var queue = NewQueue(client);
            queue.Add(CallBody("full"));
            WaitUntil(() => online.Count == 1, "the first PUT");
            queue.Add(CallBody("none"));
            var stuck = ConsentFiles().First();
            TestDefaults.BlockDelete(stuck);
            try
            {
                release.SetResult(true);

                WaitUntil(() => online.Count == 2, "the opt-out to reach the backend");
                Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));
                Assert.AreEqual(new[] { "full", "none" }, online.Statuses(), "in order, and none is not held back");
                var listed = EraseMarker.Load(_testDir);
                CollectionAssert.Contains(listed.SyncedFiles, Path.GetFileName(stuck));
                Assert.IsFalse(listed.HasEraseEntries, "it is no erase");
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [TestCase(HttpStatusCode.NoContent)]
        [TestCase(HttpStatusCode.BadRequest)]
        public void HandledCall_WithAStuckFile_IsNotSentAgainAfterARestart_ButNewerCallsAre(HttpStatusCode answer)
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(answer);
            try
            {
                var next = new Handler();
                using var nextClient = new HttpClient(next, disposeHandler: false);
                var restarted = NewQueue(nextClient);
                restarted.Resume();
                restarted.Add(CallBody("anonymous"));

                WaitUntil(() => next.Count == 1, "the newer call");
                Assert.IsTrue(restarted.WaitForIdle(TimeSpan.FromSeconds(5)));
                Assert.AreEqual(new[] { "anonymous" }, next.Statuses(), "the stale call is not replayed");
                Assert.IsTrue(File.Exists(stuck), "it is still on disk, and still not sent");
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void HandledCall_WhenTheListCannotBeSaved_HoldsItAndNewerCallsForTheNextLaunch()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            // A folder where the marker's temporary file goes: nothing can be saved, on any platform.
            Directory.CreateDirectory(AudiencePaths.ErasePendingFile(_testDir) + ".tmp");

            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = new Handler { Respond = async (n, ct) => { await release.Task.ConfigureAwait(false); return Reply(HttpStatusCode.NoContent); } };
            using var firstClient = new HttpClient(first, disposeHandler: false);
            var raised = new List<AudienceErrorCode>();
            var queue = new ConsentSyncQueue(_testDir, firstClient, Constants.ConsentUrl(), Key,
                (c, m) => { lock (raised) raised.Add(c); }, CancellationToken.None);
            queue.Add(CallBody("full"));
            WaitUntil(() => first.Count == 1, "the PUT");
            // The opt-out is made while the first call is still in flight.
            queue.Add(CallBody("none"));
            var stuck = ConsentFiles().OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).First();
            TestDefaults.BlockDelete(stuck);
            try
            {
                release.SetResult(true);
                Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));
                Assert.IsTrue(File.Exists(stuck), "precondition: the file could not be deleted");
                Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)), "precondition: nothing was saved");
                lock (raised) CollectionAssert.AreEqual(new[] { AudienceErrorCode.ConsentSyncFailed }, raised);
                Assert.AreEqual(1, first.Count, "the opt-out waits behind the held call");
                Assert.AreEqual(2, ConsentFiles().Count());

                // The fault is gone at the next launch: both calls go out, oldest first, so the latest choice wins.
                TestDefaults.AllowDelete(stuck);
                EraseMarker.ForgetUnsavedForTests(_testDir);
                var next = new Handler();
                using var nextClient = new HttpClient(next, disposeHandler: false);
                var restarted = NewQueue(nextClient);
                restarted.Resume();

                WaitUntil(() => next.Count == 2, "both calls after the restart");
                Assert.AreEqual(new[] { "full", "none" }, next.Statuses());
            }
            finally
            {
                if (File.Exists(stuck)) TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void Init_WithTheFileStillStuck_SendsNoStaleCall_RaisesNoEraseFailed_AndKeepsTheEntry()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(HttpStatusCode.NoContent);
            try
            {
                var online = new Handler();
                var raised = new List<AudienceError>();
                ImmutableAudience.Init(MakeConfigCollecting(online, raised));
                ImmutableAudience.SetConsent(ConsentLevel.None);

                WaitUntil(() => online.Count == 1, "the opt-out");
                ImmutableAudience.Shutdown();
                Assert.AreEqual(new[] { "none" }, online.Statuses(), "the stale full is not replayed");
                Assert.AreEqual(0, EraseFailures(raised), "the call was delivered: no erase was asked for");
                Assert.IsTrue(File.Exists(stuck));
                CollectionAssert.Contains(EraseMarker.Load(_testDir).SyncedFiles, Path.GetFileName(stuck));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void StuckFile_IsDeletedAtTheNextInitOnceFree_AndTheEntryGoes()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(HttpStatusCode.NoContent);
            TestDefaults.AllowDelete(stuck);
            var online = new Handler();
            var raised = new List<AudienceError>();

            ImmutableAudience.Init(MakeConfigCollecting(online, raised));
            ImmutableAudience.SetConsent(ConsentLevel.None);
            WaitUntil(() => online.Count == 1, "the opt-out");
            ImmutableAudience.Shutdown();

            Assert.IsFalse(File.Exists(stuck), "deleted by the retry at Init");
            Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)), "and the list is gone");
            Assert.AreEqual(new[] { "none" }, online.Statuses());
            Assert.AreEqual(0, EraseFailures(raised));
        }

        [Test]
        public void Init_ClearsAnEntryWhoseFileIsAlreadyGone()
        {
            EraseMarker.Save(_testDir, new EraseMarker { SyncedFiles = { "0000000000000000001_gone.json" } });

            ImmutableAudience.Init(MakeConfig(new Handler()));

            Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)), "a file that is gone counts as deleted");
        }

        [Test]
        public void StuckFile_IsDeletedWhenConsentIsRaisedOnceFree()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(HttpStatusCode.NoContent);
            ConsentStore.Save(_testDir, ConsentLevel.None);
            var online = new Handler();
            try
            {
                ImmutableAudience.Init(MakeConfig(online));
                Assert.IsTrue(File.Exists(stuck), "precondition: still stuck at Init");
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }

            ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
            WaitUntil(() => online.Count == 1, "the new call");
            ImmutableAudience.Shutdown();

            Assert.IsFalse(File.Exists(stuck));
            Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)));
            Assert.AreEqual(new[] { "anonymous" }, online.Statuses());
        }

        [Test]
        public void StuckFile_IsWarnedAboutOncePerRun()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(HttpStatusCode.NoContent);
            ConsentStore.Save(_testDir, ConsentLevel.None);
            var lines = new List<string>();
            var previousWriter = Log.Writer;
            Log.Writer = line => { lock (lines) lines.Add(line); };
            try
            {
                ImmutableAudience.Init(MakeConfig(new Handler()));
                // Raising consent from None tries the delete again.
                ImmutableAudience.SetConsent(ConsentLevel.Anonymous);
                ImmutableAudience.Shutdown();

                lock (lines)
                    Assert.AreEqual(1, lines.Count(l => l.Contains(Path.GetFileName(stuck)) && l.Contains("could not be deleted")));
            }
            finally
            {
                Log.Writer = previousWriter;
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void EraseAndStop_KeepsTheListOfHandledConsentFiles()
        {
            TestDefaults.IgnoreUnlessDeleteCanBeBlocked();
            var stuck = LeaveAHandledCallStuck(HttpStatusCode.NoContent);
            try
            {
                var raised = new List<AudienceError>();
                ImmutableAudience.Init(MakeConfigCollecting(new Handler(), raised));

                ImmutableAudience.EraseAndStop();

                var listed = EraseMarker.Load(_testDir);
                CollectionAssert.Contains(listed.SyncedFiles, Path.GetFileName(stuck),
                    "an erase does not touch the consent calls, so it must not forget which were sent");
                Assert.IsFalse(listed.Unknown);
                Assert.AreEqual(0, EraseFailures(raised));
                Assert.IsTrue(File.Exists(stuck));
            }
            finally
            {
                TestDefaults.AllowDelete(stuck);
            }
        }

        [Test]
        public void UnknownMarker_HidesNoConsentCall()
        {
            Seed(DateTime.UtcNow.Ticks - 10, "pending", CallBody("none"));
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(AudiencePaths.ErasePendingFile(_testDir), "unknown\n");
            var online = new Handler();
            using var client = new HttpClient(online, disposeHandler: false);
            var queue = NewQueue(client);

            queue.Resume();

            WaitUntil(() => online.Count == 1, "the pending opt-out");
            Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(new[] { "none" }, online.Statuses(), "an unknown list covers event files, not consent calls");
            Assert.AreEqual(0, ConsentFiles().Length);
        }

        [Test]
        public void CorruptSyncedLine_MarksTheListUnknown_ButTouchesNoConsentCall()
        {
            var now = DateTime.UtcNow.Ticks;
            Seed(now - 20, "handled", CallBody("full"));
            Seed(now - 10, "pending", CallBody("none"));
            var handled = Path.GetFileName(Directory.GetFiles(ConsentDir(), "*_handled.json").Single());
            Directory.CreateDirectory(AudiencePaths.AudienceDir(_testDir));
            File.WriteAllText(AudiencePaths.ErasePendingFile(_testDir), "synced:" + handled + "\nsynced:../escape.json\n");
            var online = new Handler();
            var raised = new List<AudienceError>();

            ImmutableAudience.Init(MakeConfigCollecting(online, raised));
            WaitUntil(() => online.Count == 1, "the pending opt-out");
            ImmutableAudience.Shutdown();

            Assert.AreEqual(new[] { "none" }, online.Statuses(), "unknown hides no consent call, and the listed one is skipped");
            Assert.IsFalse(File.Exists(Path.Combine(ConsentDir(), handled)), "the listed name is deleted");
            Assert.AreEqual(0, ConsentFiles().Length, "the pending call was sent and deleted, not erased unsent");
            Assert.IsFalse(File.Exists(AudiencePaths.ErasePendingFile(_testDir)));
            Assert.AreEqual(0, EraseFailures(raised));
        }

#if NET8_0_OR_GREATER
        // Headless build only: relies on .NET enforcing FileShare.None between two opens.
        [Test]
        public void UnreadableFile_PausesSending_SoCallsKeepTheirOrder()
        {
            var now = DateTime.UtcNow.Ticks;
            Seed(now - 20, "locked", CallBody("full"));
            Seed(now - 10, "fine", CallBody("none"));
            var lockedPath = Directory.GetFiles(ConsentDir(), "*_locked.json").Single();

            var online = new Handler();
            using var client = new HttpClient(online, disposeHandler: false);
            var queue = NewQueue(client);
            using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                queue.Resume();

                Assert.IsTrue(queue.WaitForIdle(TimeSpan.FromSeconds(5)), "sending stops once a file cannot be read");
                Assert.AreEqual(0, online.Count, "the newer call must not overtake the one that cannot be read");
                Assert.AreEqual(2, ConsentFiles().Length, "both stay on disk");
            }

            var next = new Handler();
            using var nextClient = new HttpClient(next, disposeHandler: false);
            NewQueue(nextClient).Resume();
            WaitUntil(() => next.Count == 2 && ConsentFiles().Length == 0, "the next launch to send both");
            Assert.AreEqual(new[] { "full", "none" }, next.Statuses(), "oldest first");
        }
#endif

        private ConsentSyncQueue NewQueue(HttpClient client) =>
            new ConsentSyncQueue(_testDir, client, Constants.ConsentUrl(), Key, (c, m) => { }, CancellationToken.None);

        private static TimeSpan Delay(int attempt, TimeSpan? retryAfter, double jitter) =>
            ConsentSyncQueue.RetryDelay(attempt, retryAfter, jitter);

        private AudienceConfig MakeConfig(Handler handler, Errors errors = null) =>
            new AudienceConfig
            {
                PublishableKey = Key,
                Consent = ConsentLevel.Anonymous,
                PersistentDataPath = _testDir,
                FlushIntervalSeconds = 600,
                FlushSize = 1000,
                HttpHandler = handler,
                OnError = errors != null ? errors.Add : (Action<AudienceError>)null,
            };

        private static string CallBody(string status) =>
            "{\"status\":\"" + status + "\",\"source\":\"UnitySDK\",\"anonymousId\":null}";

        private string ConsentDir() => AudiencePaths.ConsentSyncDir(_testDir);

        // Oldest first, like the SDK reads them.
        private string[] ConsentFiles()
        {
            if (!Directory.Exists(ConsentDir())) return Array.Empty<string>();
            var files = Directory.GetFiles(ConsentDir(), "*.json");
            Array.Sort(files, StringComparer.Ordinal);
            return files;
        }

        private void Seed(long ticks, string tag, string content)
        {
            Directory.CreateDirectory(ConsentDir());
            File.WriteAllText(Path.Combine(ConsentDir(), $"{ticks:D19}_{tag}.json"), content);
        }

        private static string StatusOf(string path)
        {
            try { return (string)JsonReader.DeserializeObject(File.ReadAllText(path))["status"]; }
            catch (Exception) { return null; }
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, int? retryAfterSeconds = null)
        {
            var response = new HttpResponseMessage(status);
            if (retryAfterSeconds.HasValue)
                response.Headers.Add("Retry-After", retryAfterSeconds.Value.ToString());
            return response;
        }

        private static void WaitUntil(Func<bool> condition, string what, double seconds = 5)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for {what}");
                Thread.Sleep(10);
            }
        }

        private sealed class Errors
        {
            private readonly object _lock = new object();
            private readonly List<string> _messages = new List<string>();

            internal void Add(AudienceError error)
            {
                if (error.Code != AudienceErrorCode.ConsentSyncFailed) return;
                lock (_lock) _messages.Add(error.Message);
            }

            internal int Count { get { lock (_lock) return _messages.Count; } }
            internal string[] Messages { get { lock (_lock) return _messages.ToArray(); } }
        }

        private sealed class Seen
        {
            internal HttpMethod Method;
            internal string Url;
            internal string PublishableKey;
            internal string ContentType;
        }

        // Answers consent PUTs through Respond (1-based call number); anything else gets 204.
        private sealed class Handler : HttpMessageHandler
        {
            private readonly object _lock = new object();
            private readonly List<string> _bodies = new List<string>();
            private readonly List<Seen> _requests = new List<Seen>();
            private int _inFlight;

            internal int MaxInFlight { get; private set; }

            internal Func<int, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
                (n, ct) => Task.FromResult(Reply(HttpStatusCode.NoContent));

            internal int Count { get { lock (_lock) return _bodies.Count; } }
            internal string[] Bodies() { lock (_lock) return _bodies.ToArray(); }
            internal Seen[] Requests { get { lock (_lock) return _requests.ToArray(); } }

            internal string[] Statuses() =>
                Bodies().Select(b => (string)JsonReader.DeserializeObject(b)["status"]).ToArray();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.Method != HttpMethod.Put) return Reply(HttpStatusCode.NoContent);

                var body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                request.Headers.TryGetValues(Constants.PublishableKeyHeader, out var keys);
                int n;
                lock (_lock)
                {
                    _bodies.Add(body);
                    _requests.Add(new Seen
                    {
                        Method = request.Method,
                        Url = request.RequestUri.ToString(),
                        PublishableKey = keys?.SingleOrDefault(),
                        ContentType = request.Content.Headers.ContentType?.MediaType,
                    });
                    n = _bodies.Count;
                    _inFlight++;
                    MaxInFlight = Math.Max(MaxInFlight, _inFlight);
                }

                try
                {
                    return await Respond(n, ct).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock) _inFlight -= 1;
                }
            }
        }
    }
}
