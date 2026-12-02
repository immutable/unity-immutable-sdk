#nullable enable

using System;
using System.Collections.Generic;
using System.Text;

namespace Immutable.Audience.Editor
{
    internal sealed class KeyCheck
    {
        internal KeyCheck(bool isValid, bool isTestKey, string message)
        {
            IsValid = isValid;
            IsTestKey = isTestKey;
            Message = message;
        }

        internal bool IsValid { get; }
        internal bool IsTestKey { get; }
        internal string Message { get; }
    }

    internal sealed class ServerAnswer
    {
        internal ServerAnswer(bool accepted, string headline, IReadOnlyList<string> details)
        {
            Accepted = accepted;
            Headline = headline;
            Details = details;
        }

        internal bool Accepted { get; }
        internal string Headline { get; }
        internal IReadOnlyList<string> Details { get; }
    }

    /// <summary>
    /// When the wizard opens by itself: once per user per project, and only if the project has no Init call yet.
    /// </summary>
    internal static class AutoOpenRules
    {
        internal static bool ShouldCheck(bool isBatchMode, bool isPlaying, bool alreadyHandled)
        {
            return !isBatchMode && !isPlaying && !alreadyHandled;
        }

        internal static bool ShouldOpen(bool foundInit)
        {
            return !foundInit;
        }
    }

    /// <summary>
    /// Everything the install wizard decides, with no Unity types so it runs under dotnet test.
    /// The test message is built by the SDK's own message builder, so it matches what the SDK sends.
    /// </summary>
    internal static class InstallWizardLogic
    {
        // Counted from the warehouse to see which projects ran the wizard.
        internal const string TestEventName = "immutable_audience_wizard_test";

        internal const string KeyPrefix = "pk_imapik-";
        internal const string TestKeyPrefix = "pk_imapik-test-";
        internal const string KeyPlaceholder = "YOUR_PUBLISHABLE_KEY";
        internal const string SetupClassName = "AudienceSetup";
        internal const string SetupScriptPath = "Assets/" + SetupClassName + ".cs";

        private const int MaxBodyChars = 300;

        // A real reply nests about five levels deep.
        private const int MaxJsonDepth = 32;

        internal static KeyCheck CheckKey(string? rawKey)
        {
            var key = rawKey?.Trim() ?? "";
            if (key.Length == 0)
                return new KeyCheck(false, false, "Paste your publishable key from your project in Audience.");

            foreach (var c in key)
            {
                if (char.IsWhiteSpace(c))
                    return new KeyCheck(false, false, "The key has a space or line break in it. Copy it again.");
            }

            if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal))
                return new KeyCheck(false, false, $"A publishable key starts with {KeyPrefix}. Copy it from your project in Audience.");

            if (key.Length == KeyPrefix.Length || (key.Length == TestKeyPrefix.Length && key.StartsWith(TestKeyPrefix, StringComparison.Ordinal)))
                return new KeyCheck(false, false, "The key looks cut off. Copy it again.");

            if (key.StartsWith(TestKeyPrefix, StringComparison.Ordinal))
                return new KeyCheck(true, true, "This is a test key. The live server does not accept test keys, so set the server address under Advanced.");

            return new KeyCheck(true, false, "The key format looks right.");
        }

        /// <summary>Null when the address is fine or blank (blank means the live server).</summary>
        internal static string? CheckServerUrl(string? rawUrl)
        {
            var url = rawUrl?.Trim() ?? "";
            if (url.Length == 0) return null;
            var ok = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            return ok ? null : "The server address must start with https:// (or http:// for a local server).";
        }

        /// <summary>Null means the live server.</summary>
        internal static string? NormalizeServerUrl(string? rawUrl)
        {
            var url = rawUrl?.Trim().TrimEnd('/') ?? "";
            return url.Length == 0 ? null : url;
        }

        internal static string DescribeConsent(ConsentLevel level)
        {
            switch (level)
            {
                case ConsentLevel.None:
                    return "None: nothing is collected or sent. Start here until the player has agreed, then raise it.";
                case ConsentLevel.Anonymous:
                    return "Anonymous: events carry a random install id and details about the device (its model and graphics, and on mobile an id the device gives your app). They are not linked to a player account.";
                case ConsentLevel.Full:
                    return "Full: events can be linked to a player you identify, for example by their Steam account or email. Use it only after the player agrees.";
                default:
                    return "";
            }
        }

        /// <summary>
        /// The short version, for a studio that already has code that runs once at startup.
        /// </summary>
        internal static string BuildInitSnippet(string? rawKey, ConsentLevel consent, string? serverUrl)
        {
            var sb = new StringBuilder();
            sb.Append("using Immutable.Audience;\n\n");
            AppendInitCall(sb, rawKey, consent, serverUrl, "");
            return sb.ToString();
        }

        /// <summary>
        /// A whole script to save in the project. It runs once when the game starts, before the first scene loads.
        /// </summary>
        internal static string BuildSetupScript(string? rawKey, ConsentLevel consent, string? serverUrl)
        {
            var sb = new StringBuilder();
            sb.Append("using Immutable.Audience;\n");
            sb.Append("using UnityEngine;\n\n");
            sb.Append("public static class ").Append(SetupClassName).Append("\n");
            sb.Append("{\n");
            sb.Append("    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]\n");
            sb.Append("    private static void Init()\n");
            sb.Append("    {\n");
            AppendInitCall(sb, rawKey, consent, serverUrl, "        ");
            sb.Append("    }\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static void AppendInitCall(StringBuilder sb, string? rawKey, ConsentLevel consent, string? serverUrl, string indent)
        {
            var key = rawKey?.Trim() ?? "";
            if (key.Length == 0) key = KeyPlaceholder;
            var baseUrl = NormalizeServerUrl(serverUrl);

            sb.Append(indent).Append("ImmutableAudience.Init(new AudienceConfig\n");
            sb.Append(indent).Append("{\n");
            sb.Append(indent).Append("    PublishableKey = \"").Append(Escape(key)).Append("\",\n");
            sb.Append(indent).Append("    Consent = ConsentLevel.").Append(consent).Append(",\n");
            if (baseUrl != null)
                sb.Append(indent).Append("    BaseUrl = \"").Append(Escape(baseUrl)).Append("\",\n");
            sb.Append(indent).Append("});\n");
        }

        /// <summary>
        /// One track message with test mode on, in the same envelope the SDK posts.
        /// It always carries a one-off random id at anonymous consent, whatever the studio picked.
        /// </summary>
        internal static string BuildTestPayload(string anonymousId, DateTime nowUtc)
        {
            var message = MessageBuilder.Track(
                TestEventName,
                anonymousId,
                userId: null,
                identityType: null,
                deviceId: null,
                packageVersion: Constants.LibraryVersion,
                consentLevel: ConsentLevel.Anonymous.ToLowercaseString(),
                properties: new Dictionary<string, object> { ["source"] = "unity_install_wizard" },
                sessionId: null,
                testMode: true,
                eventTimestamp: nowUtc);

            return Json.Serialize(new Dictionary<string, object>
            {
                ["messages"] = new List<object> { message },
            });
        }

        internal static ServerAnswer Interpret(int statusCode, string? body)
        {
            var details = new List<string> { $"Server status: {statusCode}." };
            var parsed = TryParse(body);

            if (statusCode >= 200 && statusCode < 300)
            {
                // A real answer always has both counts. Anything else is not the Audience server.
                if (parsed == null || !parsed.ContainsKey("accepted") || !parsed.ContainsKey("rejected"))
                {
                    details.Add("Check the server address under Advanced.");
                    return new ServerAnswer(false, "The server answered, but not like the Audience server.", details);
                }

                var reasons = RejectionReasons(parsed);
                if (CountOf(parsed, "rejected") > 0 || reasons.Count > 0)
                {
                    details.AddRange(reasons);
                    return new ServerAnswer(false, "The server rejected the test message.", details);
                }

                if (CountOf(parsed, "accepted") < 1)
                    return new ServerAnswer(false, "The server answered but did not accept the test message.", details);

                details.Add("Test messages are marked as tests, so they do not count in your boards.");
                return new ServerAnswer(true, "The server accepted the test message.", details);
            }

            var message = ExtractMessage(parsed, body);
            if (message.Length > 0) details.Add(message);

            string headline;
            if (statusCode == 400) headline = "The server rejected the request.";
            else if (statusCode == 401 || statusCode == 403) headline = "The server does not accept this key.";
            else if (statusCode == 404) headline = "The server address looks wrong: nothing was found there.";
            else if (statusCode == 429) headline = "Too many requests. Wait a minute and try again.";
            else if (statusCode >= 500) headline = "The server had a problem. Try again in a minute.";
            else headline = "The server gave an unexpected answer.";

            return new ServerAnswer(false, headline, details);
        }

        internal static ServerAnswer Unreachable(string url, string reason)
        {
            return new ServerAnswer(false, "Could not reach the server.", new List<string>
            {
                $"Address: {url}",
                reason,
                "Check your internet connection and the server address under Advanced.",
            });
        }

        /// <summary>
        /// False when the JSON nests deeper than a real reply ever does. The SDK's JSON reader recurses once per
        /// level, so a hostile reply from a server the studio typed in could overflow the stack and crash the Editor.
        /// </summary>
        internal static bool IsShallow(string json)
        {
            var depth = 0;
            var inString = false;
            for (var i = 0; i < json.Length; i++)
            {
                var c = json[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                }
                else if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{' || c == '[')
                {
                    if (++depth > MaxJsonDepth) return false;
                }
                else if (c == '}' || c == ']')
                {
                    depth = Math.Max(0, depth - 1);
                }
            }

            return true;
        }

        private static Dictionary<string, object>? TryParse(string? body)
        {
            if (string.IsNullOrWhiteSpace(body) || !IsShallow(body!)) return null;
            try
            {
                return JsonReader.DeserializeObject(body!);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static int CountOf(Dictionary<string, object>? parsed, string name)
        {
            if (parsed == null || !parsed.TryGetValue(name, out var raw)) return 0;
            switch (raw)
            {
                case int i: return i;
                case long l: return (int)l;
                case double d: return (int)d;
                default: return 0;
            }
        }

        private static List<string> RejectionReasons(Dictionary<string, object>? parsed)
        {
            var reasons = new List<string>();
            if (parsed == null || !parsed.TryGetValue("rejections", out var raw) || !(raw is List<object> list))
                return reasons;

            foreach (var item in list)
            {
                if (!(item is Dictionary<string, object> rejection)) continue;
                if (!rejection.TryGetValue("errors", out var errorsRaw) || !(errorsRaw is List<object> errors)) continue;

                foreach (var errorItem in errors)
                {
                    if (!(errorItem is Dictionary<string, object> error)) continue;
                    var field = error.TryGetValue("field", out var f) ? f as string : null;
                    var code = error.TryGetValue("code", out var c) ? c as string : null;
                    var text = error.TryGetValue("message", out var m) ? m as string : null;
                    var line = string.Join(" ", new[] { field, code }).Trim();
                    if (!string.IsNullOrEmpty(text)) line = line.Length > 0 ? $"{line}: {text}" : text!;
                    if (line.Length > 0) reasons.Add(line);
                }
            }

            return reasons;
        }

        private static string ExtractMessage(Dictionary<string, object>? parsed, string? body)
        {
            if (parsed != null)
            {
                foreach (var name in new[] { "message", "error" })
                {
                    if (parsed.TryGetValue(name, out var raw) && raw is string text && text.Length > 0)
                        return Truncate(text);
                }
            }

            return Truncate(body?.Trim() ?? "");
        }

        private static string Truncate(string text)
        {
            return text.Length <= MaxBodyChars ? text : text.Substring(0, MaxBodyChars) + "...";
        }

        private static string Escape(string value)
        {
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "")
                .Replace("\n", "");
        }
    }
}
