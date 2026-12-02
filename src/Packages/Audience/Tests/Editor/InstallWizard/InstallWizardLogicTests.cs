#nullable enable

using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Immutable.Audience.Editor.Tests
{
    [TestFixture]
    internal class InstallWizardLogicTests
    {
        private const string GoodKey = "pk_imapik-abc123";
        private const string TestKey = "pk_imapik-test-abc123";

        [Test]
        public void CheckKey_Empty_IsInvalid()
        {
            Assert.IsFalse(InstallWizardLogic.CheckKey("").IsValid);
            Assert.IsFalse(InstallWizardLogic.CheckKey(null).IsValid);
            Assert.IsFalse(InstallWizardLogic.CheckKey("   ").IsValid);
        }

        [Test]
        public void CheckKey_WrongPrefix_IsInvalidAndNamesThePrefix()
        {
            var check = InstallWizardLogic.CheckKey("sk_live_123");

            Assert.IsFalse(check.IsValid);
            StringAssert.Contains("pk_imapik-", check.Message);
        }

        [Test]
        public void CheckKey_PrefixOnly_LooksCutOff()
        {
            Assert.IsFalse(InstallWizardLogic.CheckKey("pk_imapik-").IsValid);
            Assert.IsFalse(InstallWizardLogic.CheckKey("pk_imapik-test-").IsValid);
            StringAssert.Contains("cut off", InstallWizardLogic.CheckKey("pk_imapik-").Message);
        }

        [Test]
        public void CheckKey_WithSpaceInside_IsInvalid()
        {
            Assert.IsFalse(InstallWizardLogic.CheckKey("pk_imapik-abc 123").IsValid);
        }

        [Test]
        public void CheckKey_SurroundingWhitespace_IsIgnored()
        {
            Assert.IsTrue(InstallWizardLogic.CheckKey("  " + GoodKey + "\n").IsValid);
        }

        [Test]
        public void CheckKey_TestKey_IsValidButFlagged()
        {
            var check = InstallWizardLogic.CheckKey(TestKey);

            Assert.IsTrue(check.IsValid);
            Assert.IsTrue(check.IsTestKey);
            StringAssert.Contains("server address", check.Message);
        }

        [Test]
        public void CheckKey_LiveKey_IsValidAndNotFlagged()
        {
            var check = InstallWizardLogic.CheckKey(GoodKey);

            Assert.IsTrue(check.IsValid);
            Assert.IsFalse(check.IsTestKey);
        }

        [Test]
        public void CheckServerUrl_BlankOrHttps_IsFine()
        {
            Assert.IsNull(InstallWizardLogic.CheckServerUrl(""));
            Assert.IsNull(InstallWizardLogic.CheckServerUrl(null));
            Assert.IsNull(InstallWizardLogic.CheckServerUrl("https://api.example.com"));
            Assert.IsNull(InstallWizardLogic.CheckServerUrl("http://localhost:8080"));
        }

        [Test]
        public void CheckServerUrl_WithoutScheme_IsAProblem()
        {
            Assert.IsNotNull(InstallWizardLogic.CheckServerUrl("api.example.com"));
        }

        [Test]
        public void NormalizeServerUrl_TrimsAndDropsTrailingSlash()
        {
            Assert.AreEqual("https://api.example.com", InstallWizardLogic.NormalizeServerUrl("  https://api.example.com/ "));
            Assert.IsNull(InstallWizardLogic.NormalizeServerUrl("  "));
        }

        [Test]
        public void DescribeConsent_CoversEveryLevel()
        {
            foreach (ConsentLevel level in Enum.GetValues(typeof(ConsentLevel)))
                Assert.IsNotEmpty(InstallWizardLogic.DescribeConsent(level), level.ToString());
        }

        [Test]
        public void DescribeConsent_Anonymous_SaysDeviceDetailsAreSent()
        {
            StringAssert.Contains("device", InstallWizardLogic.DescribeConsent(ConsentLevel.Anonymous));
        }

        [Test]
        public void BuildInitSnippet_IsJustTheUsingLineAndTheInitCall()
        {
            var snippet = InstallWizardLogic.BuildInitSnippet(GoodKey, ConsentLevel.Full, null);

            StringAssert.StartsWith("using Immutable.Audience;", snippet);
            StringAssert.Contains("ImmutableAudience.Init(new AudienceConfig", snippet);
            StringAssert.Contains("PublishableKey = \"" + GoodKey + "\"", snippet);
            StringAssert.Contains("Consent = ConsentLevel.Full", snippet);
            StringAssert.DoesNotContain("BaseUrl", snippet);
            StringAssert.DoesNotContain("RuntimeInitializeOnLoadMethod", snippet);
            StringAssert.DoesNotContain("class ", snippet);
        }

        [Test]
        public void BuildInitSnippet_WithServerAddress_AddsBaseUrl()
        {
            var snippet = InstallWizardLogic.BuildInitSnippet(TestKey, ConsentLevel.Anonymous, "https://api.example.com/");

            StringAssert.Contains("BaseUrl = \"https://api.example.com\"", snippet);
        }

        [Test]
        public void BuildInitSnippet_EmptyKey_UsesPlaceholder()
        {
            StringAssert.Contains(
                InstallWizardLogic.KeyPlaceholder,
                InstallWizardLogic.BuildInitSnippet("", ConsentLevel.None, null));
        }

        [Test]
        public void BuildInitSnippet_EscapesQuotes()
        {
            StringAssert.Contains(
                "pk_imapik-a\\\"b",
                InstallWizardLogic.BuildInitSnippet("pk_imapik-a\"b", ConsentLevel.None, null));
        }

        [Test]
        public void BuildSetupScript_UsesKeyAndConsent()
        {
            var script = InstallWizardLogic.BuildSetupScript(GoodKey, ConsentLevel.Full, null);

            StringAssert.Contains("ImmutableAudience.Init(new AudienceConfig", script);
            StringAssert.Contains("PublishableKey = \"" + GoodKey + "\"", script);
            StringAssert.Contains("Consent = ConsentLevel.Full", script);
            StringAssert.DoesNotContain("BaseUrl", script);
        }

        [Test]
        public void BuildSetupScript_IsAWholeScriptThatRunsBeforeTheFirstScene()
        {
            var script = InstallWizardLogic.BuildSetupScript(GoodKey, ConsentLevel.Anonymous, null);

            StringAssert.Contains("using Immutable.Audience;", script);
            StringAssert.Contains("using UnityEngine;", script);
            StringAssert.Contains("public static class " + InstallWizardLogic.SetupClassName, script);
            StringAssert.Contains("[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]", script);
            StringAssert.StartsWith("Assets/", InstallWizardLogic.SetupScriptPath);
            StringAssert.EndsWith(InstallWizardLogic.SetupClassName + ".cs", InstallWizardLogic.SetupScriptPath);
        }

        [Test]
        public void BuildSetupScript_IsFoundByTheProjectScan()
        {
            var script = InstallWizardLogic.BuildSetupScript(GoodKey, ConsentLevel.Anonymous, null);

            var result = ProjectScanner.Scan(new[]
            {
                new KeyValuePair<string, string>(InstallWizardLogic.SetupScriptPath, script),
            });

            Assert.IsTrue(result.FoundInit);
            Assert.IsFalse(result.TestModeOn);
        }

        [Test]
        public void BuildSetupScript_WithServerAddress_AddsBaseUrl()
        {
            var script = InstallWizardLogic.BuildSetupScript(TestKey, ConsentLevel.Anonymous, "https://api.example.com/");

            StringAssert.Contains("BaseUrl = \"https://api.example.com\"", script);
        }

        [Test]
        public void BuildSetupScript_EmptyKey_UsesPlaceholder()
        {
            var script = InstallWizardLogic.BuildSetupScript("", ConsentLevel.None, null);

            StringAssert.Contains(InstallWizardLogic.KeyPlaceholder, script);
        }

        [Test]
        public void BuildSetupScript_EscapesQuotes()
        {
            var script = InstallWizardLogic.BuildSetupScript("pk_imapik-a\"b", ConsentLevel.None, null);

            StringAssert.Contains("pk_imapik-a\\\"b", script);
        }

        [Test]
        public void BuildTestPayload_IsOneTestModeTrackMessage()
        {
            var now = new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);

            var payload = InstallWizardLogic.BuildTestPayload("anon-1", now);

            var root = JsonReader.DeserializeObject(payload);
            var messages = (List<object>)root["messages"];
            Assert.AreEqual(1, messages.Count);
            var message = (Dictionary<string, object>)messages[0];
            Assert.AreEqual("track", message["type"]);
            Assert.AreEqual(InstallWizardLogic.TestEventName, message["eventName"]);
            Assert.AreEqual(true, message["test"]);
            Assert.AreEqual("anon-1", message["anonymousId"]);
            Assert.AreEqual("anonymous", message["consentLevel"]);
            Assert.AreEqual("unity", message["surface"]);
            Assert.IsFalse(message.ContainsKey("userId"));
            Assert.IsNotEmpty((string)message["messageId"]);
            StringAssert.StartsWith("2026-12-01T10:30:00", (string)message["eventTimestamp"]);
        }

        [Test]
        public void BuildTestPayload_CarriesNoIdentifyingFields()
        {
            var payload = InstallWizardLogic.BuildTestPayload("anon-1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

            var message = (Dictionary<string, object>)((List<object>)JsonReader.DeserializeObject(payload)["messages"])[0];
            foreach (var name in new[] { "userId", "identityType", "deviceId", "sessionId" })
                Assert.IsFalse(message.ContainsKey(name), name);

            CollectionAssert.AreEquivalent(new[] { "source" }, ((Dictionary<string, object>)message["properties"]).Keys);
            CollectionAssert.AreEquivalent(new[] { "library", "libraryVersion" }, ((Dictionary<string, object>)message["context"]).Keys);
        }

        [Test]
        public void TestEventName_IsDistinctiveAndNotReserved()
        {
            StringAssert.StartsWith("immutable_audience_wizard", InstallWizardLogic.TestEventName);
            Assert.IsFalse(InstallWizardLogic.TestEventName.StartsWith("_", StringComparison.Ordinal));
        }

        [Test]
        public void Interpret_Accepted_SaysSoAndThatTestEventsDoNotCount()
        {
            var answer = InstallWizardLogic.Interpret(200, "{\"accepted\":1,\"rejected\":0}");

            Assert.IsTrue(answer.Accepted);
            StringAssert.Contains("accepted", answer.Headline);
            StringAssert.Contains("do not count in your boards", string.Join(" ", answer.Details));
        }

        [Test]
        public void Interpret_EmptyOrHtmlBodyOn2xx_IsNotTheAudienceServer()
        {
            foreach (var body in new[] { "", "<html><body>Welcome</body></html>", "{\"ok\":true}" })
            {
                var answer = InstallWizardLogic.Interpret(200, body);

                Assert.IsFalse(answer.Accepted, body);
                StringAssert.Contains("not like the Audience server", answer.Headline);
            }
        }

        [Test]
        public void Interpret_NothingAcceptedAndNothingRejected_IsNotAccepted()
        {
            var answer = InstallWizardLogic.Interpret(200, "{\"accepted\":0,\"rejected\":0,\"rejections\":[]}");

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("did not accept", answer.Headline);
        }

        [Test]
        public void Interpret_RejectedCountWithoutAList_IsRejected()
        {
            var answer = InstallWizardLogic.Interpret(200, "{\"accepted\":0,\"rejected\":2,\"rejections\":[]}");

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("rejected", answer.Headline);
        }

        [Test]
        public void Interpret_PartiallyRejected_ListsTheReasons()
        {
            var body = "{\"accepted\":0,\"rejected\":1,\"rejections\":[{\"messageId\":\"m1\",\"errors\":"
                + "[{\"field\":\"eventName\",\"code\":\"INVALID_VALUE\",\"message\":\"eventName is not allowed\"}]}]}";

            var answer = InstallWizardLogic.Interpret(200, body);

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("rejected", answer.Headline);
            StringAssert.Contains("eventName INVALID_VALUE: eventName is not allowed", string.Join("\n", answer.Details));
        }

        [Test]
        public void Interpret_BadRequestWithMessage_ShowsTheServersMessage()
        {
            var answer = InstallWizardLogic.Interpret(400, "{\"message\":\"publishable key must start with pk_imapik-test-\"}");

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("publishable key must start with pk_imapik-test-", string.Join("\n", answer.Details));
        }

        [Test]
        public void Interpret_ErrorStatuses_GetTheRightHeadline()
        {
            StringAssert.Contains("does not accept this key", InstallWizardLogic.Interpret(401, "").Headline);
            StringAssert.Contains("does not accept this key", InstallWizardLogic.Interpret(403, "").Headline);
            StringAssert.Contains("nothing was found", InstallWizardLogic.Interpret(404, "").Headline);
            StringAssert.Contains("Too many requests", InstallWizardLogic.Interpret(429, "").Headline);
            StringAssert.Contains("had a problem", InstallWizardLogic.Interpret(503, "").Headline);
            StringAssert.Contains("unexpected", InstallWizardLogic.Interpret(418, "").Headline);
        }

        [Test]
        public void Interpret_NonJsonBody_ShowsTheTextTrimmed()
        {
            var longBody = new string('x', 1000);

            var answer = InstallWizardLogic.Interpret(500, longBody);

            Assert.LessOrEqual(string.Join("\n", answer.Details).Length, 400);
        }

        [Test]
        public void IsShallow_AcceptsARealReplyAndRejectsDeepNesting()
        {
            Assert.IsTrue(InstallWizardLogic.IsShallow(
                "{\"success\":true,\"accepted\":0,\"rejected\":1,\"rejections\":[{\"messageId\":\"m\",\"errors\":[{\"field\":\"f\",\"code\":\"c\",\"message\":\"m\"}]}]}"));
            Assert.IsTrue(InstallWizardLogic.IsShallow(new string('[', 32)));
            Assert.IsFalse(InstallWizardLogic.IsShallow(new string('[', 33)));
        }

        [Test]
        public void IsShallow_IgnoresBracketsInsideStrings()
        {
            Assert.IsTrue(InstallWizardLogic.IsShallow("{\"a\":\"" + new string('[', 100) + "\"}"));
            Assert.IsTrue(InstallWizardLogic.IsShallow("{\"a\":\"\\\"" + new string('{', 100) + "\"}"));
        }

        [Test]
        public void IsShallow_ClosingBracketsDoNotBankCredit()
        {
            Assert.IsFalse(InstallWizardLogic.IsShallow(new string(']', 100) + new string('[', 33)));
        }

        [Test]
        public void Interpret_HugelyNestedReply_IsNotParsedAndDoesNotCrash()
        {
            var body = new string('[', 200000) + new string(']', 200000);

            var answer = InstallWizardLogic.Interpret(200, body);

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("not like the Audience server", answer.Headline);
        }

        [Test]
        public void Unreachable_NamesTheAddressAndTheReason()
        {
            var answer = InstallWizardLogic.Unreachable("https://x.example", "no route");

            Assert.IsFalse(answer.Accepted);
            StringAssert.Contains("https://x.example", string.Join("\n", answer.Details));
            StringAssert.Contains("no route", string.Join("\n", answer.Details));
        }

        [Test]
        public void AutoOpenRules_ChecksOnlyOnceAndNeverInBatchModeOrPlayMode()
        {
            Assert.IsTrue(AutoOpenRules.ShouldCheck(isBatchMode: false, isPlaying: false, alreadyHandled: false));
            Assert.IsFalse(AutoOpenRules.ShouldCheck(isBatchMode: false, isPlaying: false, alreadyHandled: true));
            Assert.IsFalse(AutoOpenRules.ShouldCheck(isBatchMode: true, isPlaying: false, alreadyHandled: false));
            Assert.IsFalse(AutoOpenRules.ShouldCheck(isBatchMode: false, isPlaying: true, alreadyHandled: false));
        }

        [Test]
        public void AutoOpenRules_OpensOnlyWhenThereIsNoInitCall()
        {
            Assert.IsTrue(AutoOpenRules.ShouldOpen(foundInit: false));
            Assert.IsFalse(AutoOpenRules.ShouldOpen(foundInit: true));
        }

        [Test]
        public void Wording_NeverPointsTheStudioAtHub()
        {
            var texts = new List<string>();

            foreach (var key in new[] { "", "sk_1", "pk_imapik-a b", "pk_imapik-", TestKey, GoodKey })
                texts.Add(InstallWizardLogic.CheckKey(key).Message);
            foreach (ConsentLevel level in Enum.GetValues(typeof(ConsentLevel)))
                texts.Add(InstallWizardLogic.DescribeConsent(level));
            texts.Add(InstallWizardLogic.CheckServerUrl("example.com") ?? "");

            var answers = new List<ServerAnswer>
            {
                InstallWizardLogic.Interpret(200, "{\"accepted\":1,\"rejected\":0,\"rejections\":[]}"),
                InstallWizardLogic.Interpret(200, "{\"accepted\":0,\"rejected\":1,\"rejections\":[]}"),
                InstallWizardLogic.Interpret(200, "<html></html>"),
                InstallWizardLogic.Interpret(400, "{\"message\":\"bad\"}"),
                InstallWizardLogic.Interpret(401, ""),
                InstallWizardLogic.Interpret(404, ""),
                InstallWizardLogic.Interpret(429, ""),
                InstallWizardLogic.Interpret(503, ""),
                InstallWizardLogic.Unreachable("https://x.example", "no route"),
            };
            foreach (var answer in answers)
                texts.Add(answer.Headline + " " + string.Join(" ", answer.Details));

            foreach (var text in texts)
            {
                StringAssert.DoesNotContain("Hub", text);
                StringAssert.DoesNotContain("dashboard", text);
            }
        }
    }
}
