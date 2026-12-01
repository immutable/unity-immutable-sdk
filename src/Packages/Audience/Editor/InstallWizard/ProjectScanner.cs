#nullable enable

using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Immutable.Audience.Editor
{
    internal enum ScanSeverity
    {
        Info,
        Warning,
    }

    internal sealed class ScanLine
    {
        internal ScanLine(ScanSeverity severity, string text)
        {
            Severity = severity;
            Text = text;
        }

        internal ScanSeverity Severity { get; }
        internal string Text { get; }
    }

    internal sealed class ProjectScanResult
    {
        internal ProjectScanResult(bool foundInit, bool testModeOn, IReadOnlyList<ScanLine> lines)
        {
            FoundInit = foundInit;
            TestModeOn = testModeOn;
            Lines = lines;
        }

        internal bool FoundInit { get; }
        internal bool TestModeOn { get; }
        internal IReadOnlyList<ScanLine> Lines { get; }
    }

    /// <summary>
    /// Looks through a project's scripts for an Init call and for TestMode left on.
    /// It reads text only and never changes the project.
    /// </summary>
    internal static class ProjectScanner
    {
        private const int MaxListedPaths = 5;

        private static readonly Regex InitCall = new Regex(@"\bImmutableAudience\s*\.\s*Init\s*\(", RegexOptions.Compiled);
        private static readonly Regex TestModeTrue = new Regex(@"\bTestMode\s*=\s*true\b", RegexOptions.Compiled);

        // Init called without the class name, through `using static`, or through an alias for the class.
        private const string ClassPath = @"(?:global::)?Immutable\s*\.\s*Audience\s*\.\s*ImmutableAudience";
        private static readonly Regex UsingStatic = new Regex(@"\busing\s+static\s+" + ClassPath + @"\s*;", RegexOptions.Compiled);
        private static readonly Regex UsingAlias = new Regex(@"\busing\s+(\w+)\s*=\s*" + ClassPath + @"\s*;", RegexOptions.Compiled);
        private static readonly Regex BareInitCall = new Regex(@"(?<![\w.])(?<!\bvoid\s+)Init\s*\(", RegexOptions.Compiled);

        internal static ProjectScanResult Scan(IEnumerable<KeyValuePair<string, string>> scripts)
        {
            var initPaths = new List<string>();
            var testModePaths = new List<string>();
            var checkedCount = 0;

            foreach (var script in scripts)
            {
                checkedCount++;
                var code = StripComments(script.Value);
                if (CallsInit(code)) initPaths.Add(script.Key);
                if (code.Contains("AudienceConfig") && TestModeTrue.IsMatch(code)) testModePaths.Add(script.Key);
            }

            var lines = new List<ScanLine>();
            if (initPaths.Count > 0)
            {
                lines.Add(new ScanLine(ScanSeverity.Info,
                    $"Found ImmutableAudience.Init in {Describe(initPaths)}."));
            }
            else
            {
                lines.Add(new ScanLine(ScanSeverity.Warning,
                    $"No ImmutableAudience.Init call found in {checkedCount} script(s). Add the code from step 4 to your project."));
            }

            if (testModePaths.Count > 0)
            {
                lines.Add(new ScanLine(ScanSeverity.Warning,
                    $"TestMode is set to true in {Describe(testModePaths)}. Turn this off before you release."));
            }
            else if (initPaths.Count > 0)
            {
                lines.Add(new ScanLine(ScanSeverity.Info, "No leftover TestMode = true found."));
            }

            return new ProjectScanResult(initPaths.Count > 0, testModePaths.Count > 0, lines);
        }

        private static bool CallsInit(string code)
        {
            if (InitCall.IsMatch(code)) return true;
            if (UsingStatic.IsMatch(code) && BareInitCall.IsMatch(code)) return true;

            foreach (Match alias in UsingAlias.Matches(code))
            {
                var call = @"\b" + Regex.Escape(alias.Groups[1].Value) + @"\s*\.\s*Init\s*\(";
                if (Regex.IsMatch(code, call)) return true;
            }

            return false;
        }

        /// <summary>Removes comments and blanks string contents, so only real code is searched.</summary>
        internal static string StripComments(string source)
        {
            var sb = new StringBuilder(source.Length);
            var i = 0;
            while (i < source.Length)
            {
                var c = source[i];
                var next = i + 1 < source.Length ? source[i + 1] : '\0';

                if (c == '/' && next == '/')
                {
                    while (i < source.Length && source[i] != '\n') i++;
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')) i++;
                    i += 2;
                    sb.Append(' ');
                    continue;
                }

                var verbatimPrefix = VerbatimPrefixLength(source, i);
                if (verbatimPrefix > 0)
                {
                    i += verbatimPrefix;
                    while (i < source.Length)
                    {
                        if (source[i] == '"')
                        {
                            if (i + 1 < source.Length && source[i + 1] == '"')
                            {
                                i += 2;
                                continue;
                            }

                            break;
                        }

                        i++;
                    }

                    sb.Append("\"\"");
                    i++;
                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    i++;
                    while (i < source.Length && source[i] != c && source[i] != '\n')
                    {
                        if (source[i] == '\\') i++;
                        i++;
                    }

                    sb.Append(c).Append(c);
                    if (i < source.Length && source[i] == c) i++;
                    continue;
                }

                sb.Append(c);
                i++;
            }

            return sb.ToString();
        }

        // Length of @" or $@" or @$" at the position, or 0.
        private static int VerbatimPrefixLength(string s, int i)
        {
            if (s[i] == '@' && i + 1 < s.Length && s[i + 1] == '"') return 2;
            if (i + 2 < s.Length && s[i + 2] == '"'
                && ((s[i] == '@' && s[i + 1] == '$') || (s[i] == '$' && s[i + 1] == '@')))
                return 3;
            return 0;
        }

        private static string Describe(List<string> paths)
        {
            if (paths.Count <= MaxListedPaths) return string.Join(", ", paths);
            return string.Join(", ", paths.GetRange(0, MaxListedPaths)) + $" and {paths.Count - MaxListedPaths} more";
        }
    }
}
