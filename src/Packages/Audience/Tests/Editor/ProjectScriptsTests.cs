#nullable enable

using System;
using System.IO;
using NUnit.Framework;

namespace Immutable.Audience.Editor.Tests
{
    [TestFixture]
    internal class ProjectScriptsTests
    {
        [Test]
        public void List_NeverIncludesThisPackagesOwnScripts()
        {
            // Its tests and samples call Init, so including them would make every project look set up.
            foreach (var script in ProjectScripts.List())
                StringAssert.DoesNotStartWith("Packages/com.immutable.audience/", script.AssetPath);
        }

        [Test]
        public void List_OnlyReturnsCSharpFilesFromAssetsOrPackages()
        {
            foreach (var script in ProjectScripts.List())
            {
                StringAssert.EndsWith(".cs", script.AssetPath);
                Assert.IsTrue(
                    script.AssetPath.StartsWith("Assets/") || script.AssetPath.StartsWith("Packages/"),
                    script.AssetPath);
            }
        }

        [Test]
        public void ToDiskPath_PutsAssetPathsUnderTheProjectFolder()
        {
            var diskPath = ProjectScripts.ToDiskPath("Assets/Game.cs");

            Assert.IsTrue(Path.IsPathRooted(diskPath), diskPath);
            StringAssert.EndsWith("Game.cs", diskPath);
        }

        [Test]
        public void FindByFileName_FindsAMovedCopyWithoutCase()
        {
            var files = new[]
            {
                new ScriptFile("Assets/Game.cs", "/p/Assets/Game.cs"),
                new ScriptFile("Assets/Scripts/audiencesetup.cs", "/p/Assets/Scripts/audiencesetup.cs"),
            };

            Assert.AreEqual("Assets/Scripts/audiencesetup.cs", ProjectScripts.FindByFileName(files, "AudienceSetup.cs"));
        }

        [Test]
        public void FindByFileName_ReturnsNullWhenThereIsNone()
        {
            var files = new[] { new ScriptFile("Assets/Game.cs", "/p/Assets/Game.cs") };

            Assert.IsNull(ProjectScripts.FindByFileName(files, "AudienceSetup.cs"));
        }

        [Test]
        public void ReadText_ReadsFilesAndSkipsMissingOnes()
        {
            var folder = Path.Combine(Path.GetTempPath(), "audience-wizard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var real = Path.Combine(folder, "Game.cs");
                File.WriteAllText(real, "ImmutableAudience.Init(cfg);");
                var files = new[]
                {
                    new ScriptFile("Assets/Game.cs", real),
                    new ScriptFile("Assets/Gone.cs", Path.Combine(folder, "Gone.cs")),
                };

                var result = ProjectScanner.Scan(ProjectScripts.ReadText(files));

                Assert.IsTrue(result.FoundInit);
                StringAssert.Contains("Assets/Game.cs", result.Lines[0].Text);
                StringAssert.DoesNotContain("Gone.cs", result.Lines[0].Text);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [Test]
        public void ScanAsync_FinishesWithoutTouchingUnityOffTheMainThread()
        {
            var task = ProjectScripts.ScanAsync();

            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(60)), "The scan did not finish.");
            Assert.IsFalse(task.IsFaulted, task.Exception?.GetBaseException().Message);
            Assert.IsNotNull(task.Result);
        }
    }
}
