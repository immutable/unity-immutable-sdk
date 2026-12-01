#nullable enable

using System.Collections.Generic;
using NUnit.Framework;

namespace Immutable.Audience.Editor.Tests
{
    [TestFixture]
    internal class ProjectScannerTests
    {
        private static ProjectScanResult Scan(params (string Path, string Text)[] scripts)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var script in scripts) pairs.Add(new KeyValuePair<string, string>(script.Path, script.Text));
            return ProjectScanner.Scan(pairs);
        }

        [Test]
        public void Scan_FindsAnInitCall()
        {
            var result = Scan(("Assets/Game.cs", "void Start() { ImmutableAudience.Init(new AudienceConfig()); }"));

            Assert.IsTrue(result.FoundInit);
            StringAssert.Contains("Assets/Game.cs", result.Lines[0].Text);
            Assert.AreEqual(ScanSeverity.Info, result.Lines[0].Severity);
        }

        [Test]
        public void Scan_InitAndNoTestMode_ConfirmsTestModeIsOff()
        {
            var result = Scan(("Assets/Game.cs", "ImmutableAudience.Init(new AudienceConfig { TestMode = false });"));

            Assert.AreEqual(2, result.Lines.Count);
            Assert.AreEqual(ScanSeverity.Info, result.Lines[1].Severity);
            StringAssert.Contains("No leftover TestMode", result.Lines[1].Text);
        }

        [Test]
        public void Scan_NoInit_DoesNotClaimTestModeIsOff()
        {
            var result = Scan(("Assets/A.cs", "class A {}"));

            Assert.AreEqual(1, result.Lines.Count);
        }

        [Test]
        public void Scan_NoInit_WarnsAndCountsScripts()
        {
            var result = Scan(("Assets/A.cs", "class A {}"), ("Assets/B.cs", "class B {}"));

            Assert.IsFalse(result.FoundInit);
            Assert.AreEqual(ScanSeverity.Warning, result.Lines[0].Severity);
            StringAssert.Contains("2 script(s)", result.Lines[0].Text);
        }

        [Test]
        public void Scan_NoScripts_WarnsThereIsNoInit()
        {
            var result = Scan();

            Assert.IsFalse(result.FoundInit);
            StringAssert.Contains("0 script(s)", result.Lines[0].Text);
        }

        [Test]
        public void Scan_InitOnlyInAComment_IsNotCounted()
        {
            var result = Scan(("Assets/Game.cs", "// ImmutableAudience.Init(config);\n/* ImmutableAudience.Init(config); */"));

            Assert.IsFalse(result.FoundInit);
        }

        [Test]
        public void Scan_InitWithSpacesAroundTheDot_IsFound()
        {
            Assert.IsTrue(Scan(("Assets/Game.cs", "ImmutableAudience . Init (cfg);")).FoundInit);
        }

        [Test]
        public void Scan_InitThroughUsingStatic_IsFound()
        {
            var code = "using static Immutable.Audience.ImmutableAudience;\nclass A { void Start() { Init(new AudienceConfig()); } }";

            Assert.IsTrue(Scan(("Assets/A.cs", code)).FoundInit);
        }

        [Test]
        public void Scan_UsingStaticWithOnlyAnInitMethodDeclaration_IsNotACall()
        {
            var code = "using static Immutable.Audience.ImmutableAudience;\nclass A { void Init() { } }";

            Assert.IsFalse(Scan(("Assets/A.cs", code)).FoundInit);
        }

        [Test]
        public void Scan_BareInitWithoutTheUsingStatic_IsNotCounted()
        {
            Assert.IsFalse(Scan(("Assets/A.cs", "class A { void Start() { Init(cfg); } }")).FoundInit);
        }

        [Test]
        public void Scan_InitThroughAnAlias_IsFound()
        {
            var code = "using IA = Immutable.Audience.ImmutableAudience;\nclass A { void Start() { IA.Init(cfg); } }";

            Assert.IsTrue(Scan(("Assets/A.cs", code)).FoundInit);
        }

        [Test]
        public void Scan_AliasThatIsNeverUsedToCallInit_IsNotCounted()
        {
            var code = "using IA = Immutable.Audience.ImmutableAudience;\nclass A { void Start() { Other.Init(cfg); } }";

            Assert.IsFalse(Scan(("Assets/A.cs", code)).FoundInit);
        }

        [Test]
        public void Scan_UsingStaticInAComment_IsNotCounted()
        {
            var code = "// using static Immutable.Audience.ImmutableAudience;\nclass A { void Start() { Init(cfg); } }";

            Assert.IsFalse(Scan(("Assets/A.cs", code)).FoundInit);
        }

        [Test]
        public void Scan_TestModeTrue_WarnsToTurnItOff()
        {
            var result = Scan(("Assets/Game.cs",
                "ImmutableAudience.Init(new AudienceConfig { PublishableKey = \"k\", TestMode = true });"));

            Assert.IsTrue(result.TestModeOn);
            var warning = result.Lines[result.Lines.Count - 1];
            Assert.AreEqual(ScanSeverity.Warning, warning.Severity);
            StringAssert.Contains("Turn this off before you release", warning.Text);
        }

        [Test]
        public void Scan_TestModeFalse_IsNotFlagged()
        {
            var result = Scan(("Assets/Game.cs", "var c = new AudienceConfig { TestMode = false };"));

            Assert.IsFalse(result.TestModeOn);
        }

        [Test]
        public void Scan_TestModeInAComment_IsNotFlagged()
        {
            var result = Scan(("Assets/Game.cs", "var c = new AudienceConfig(); // TestMode = true for now"));

            Assert.IsFalse(result.TestModeOn);
        }

        [Test]
        public void Scan_TestModeAfterAUrlOnTheSameLine_IsStillFlagged()
        {
            var result = Scan(("Assets/Game.cs",
                "var c = new AudienceConfig { BaseUrl = \"https://x.example\", TestMode = true };"));

            Assert.IsTrue(result.TestModeOn);
        }

        [Test]
        public void Scan_TestModeInAnUnrelatedFile_IsNotFlagged()
        {
            var result = Scan(("Assets/Other.cs", "var settings = new OtherThing { TestMode = true };"));

            Assert.IsFalse(result.TestModeOn);
        }

        [Test]
        public void Scan_ManyInitFiles_ListsFiveAndCountsTheRest()
        {
            var scripts = new List<(string, string)>();
            for (var i = 0; i < 7; i++) scripts.Add(($"Assets/S{i}.cs", "ImmutableAudience.Init(cfg);"));

            var result = Scan(scripts.ToArray());

            StringAssert.Contains("and 2 more", result.Lines[0].Text);
        }

        [Test]
        public void StripComments_BlanksStringContents()
        {
            var stripped = ProjectScanner.StripComments("var u = \"https://x.example\"; // note");

            StringAssert.Contains("var u = \"\";", stripped);
            StringAssert.DoesNotContain("x.example", stripped);
            StringAssert.DoesNotContain("note", stripped);
        }

        [Test]
        public void StripComments_HandlesVerbatimAndEscapedStrings()
        {
            var stripped = ProjectScanner.StripComments(
                "var a = @\"C:\\dir // not a comment\"; var b = \"q\\\"//x\"; var c = 2; // gone");

            StringAssert.DoesNotContain("not a comment", stripped);
            StringAssert.Contains("var c = 2;", stripped);
            StringAssert.DoesNotContain("gone", stripped);
        }

        [Test]
        public void Scan_InitInsideAStringLiteral_IsNotCounted()
        {
            var result = Scan(("Assets/Game.cs", "Debug.Log(\"Call ImmutableAudience.Init first\");"));

            Assert.IsFalse(result.FoundInit);
        }

        [Test]
        public void Scan_CrLfLineEndings_AreFine()
        {
            var result = Scan(("Assets/Game.cs", "// TestMode = true\r\nImmutableAudience.Init(cfg);\r\n"));

            Assert.IsTrue(result.FoundInit);
            Assert.IsFalse(result.TestModeOn);
        }

        [Test]
        public void Scan_TestModeSetOnAVariable_IsFlagged()
        {
            var result = Scan(("Assets/Game.cs", "var config = new AudienceConfig();\nconfig.TestMode = true;"));

            Assert.IsTrue(result.TestModeOn);
        }

        [Test]
        public void Scan_InterpolatedVerbatimStrings_DoNotHideLaterCode()
        {
            Assert.IsTrue(Scan(("Assets/A.cs", "var s = @$\"say \"\"hi\"\" {x}\"; ImmutableAudience.Init(cfg);")).FoundInit);
            Assert.IsTrue(Scan(("Assets/B.cs", "var s = $@\"say \"\"hi\"\" {x}\"; ImmutableAudience.Init(cfg);")).FoundInit);
        }

        [Test]
        public void Scan_ApostropheInARegion_DoesNotSwallowCode()
        {
            var result = Scan(("Assets/Game.cs", "#region Player's data\nImmutableAudience.Init(cfg);\n#endregion"));

            Assert.IsTrue(result.FoundInit);
        }

        [Test]
        public void StripComments_UnterminatedBlockComment_DoesNotThrow()
        {
            Assert.DoesNotThrow(() => ProjectScanner.StripComments("code /* never closed"));
        }
    }
}
