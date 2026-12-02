#nullable enable

using System.Collections.Generic;
using NUnit.Framework;
using Immutable.Audience.Unity;
using UnityEngine;

namespace Immutable.Audience.Tests
{
    [TestFixture]
    internal class DeviceCollectorTests
    {
        // -----------------------------------------------------------------
        // CollectContext
        // -----------------------------------------------------------------

        [Test]
        public void CollectContext_AlwaysContainsUserAgent()
        {
            var ctx = DeviceCollector.CollectContext();
            Assert.IsTrue(ctx.ContainsKey("userAgent"), "userAgent must always be present");
            Assert.IsNotNull(ctx["userAgent"]);
        }

        [Test]
        public void CollectContext_UserAgent_DoesNotExceed256Chars()
        {
            var ctx = DeviceCollector.CollectContext();
            Assert.LessOrEqual(ctx["userAgent"].ToString()!.Length, 256);
        }

        [Test]
        public void CollectContext_KnownStringKeys_AreWithin256Chars()
        {
            var ctx = DeviceCollector.CollectContext();
            foreach (var key in new[] { "userAgent", "timezone", "locale", "screen" })
            {
                if (!ctx.TryGetValue(key, out var val)) continue;
                Assert.LessOrEqual(val.ToString()!.Length, 256,
                    $"context[{key}] exceeds 256 chars");
            }
        }

        // -----------------------------------------------------------------
        // CollectGameLaunchProperties
        // -----------------------------------------------------------------

        [Test]
        public void CollectGameLaunchProperties_AlwaysContainsCrossPlatformFields()
        {
            var props = DeviceCollector.CollectGameLaunchProperties();
            foreach (var key in new[] {
                "platform", "is_editor", "version", "build_guid", "unity_version",
                "os_family", "device_model", "gpu", "gpu_vendor",
                "cpu", "cpu_cores", "ram_mb" })
            {
                Assert.IsTrue(props.ContainsKey(key), $"expected key '{key}' to be present");
            }
        }

        [Test]
        public void CollectGameLaunchProperties_StringFields_DoNotExceed256Chars()
        {
            var props = DeviceCollector.CollectGameLaunchProperties();
            foreach (var key in new[] {
                "platform", "version", "build_guid", "unity_version",
                "os_family", "device_model", "gpu", "gpu_vendor", "cpu" })
            {
                if (!props.TryGetValue(key, out var val)) continue;
                if (val is not string s) continue;
                Assert.LessOrEqual(s.Length, 256, $"props[{key}] exceeds 256 chars");
            }
        }

        [Test]
        public void CollectGameLaunchProperties_ScreenDpi_AbsentWhenZero()
        {
            // Screen.dpi returns 0 on some Linux WMs; the implementation
            // must omit the key rather than forwarding a zero value.
            var props = DeviceCollector.CollectGameLaunchProperties();
            if (props.TryGetValue("screen_dpi", out var dpi))
                Assert.Greater((int)dpi, 0, "screen_dpi must not be 0 when present");
        }

        // -----------------------------------------------------------------
        // Hardware device ids are not sent: the SDK's own device_id replaces them
        // -----------------------------------------------------------------

        private static readonly string[] NeverSentKeys = { "android_id", "idfv" };

        [TestCase(RuntimePlatform.Android)]
        [TestCase(RuntimePlatform.IPhonePlayer)]
        [TestCase(RuntimePlatform.WindowsPlayer)]
        public void CollectGameLaunchProperties_NeverContainsHardwareDeviceIds(RuntimePlatform platform)
        {
            var props = DeviceCollector.CollectGameLaunchProperties(platform);
            foreach (var key in NeverSentKeys)
                Assert.IsFalse(props.ContainsKey(key), $"{key} must not be sent on {platform}");
        }

        [Test]
        public void CollectGameLaunchProperties_Android_DoesNotSendDeviceUniqueIdentifierUnderAnyKey()
        {
            var uid = SystemInfo.deviceUniqueIdentifier;
            if (string.IsNullOrEmpty(uid) || uid == SystemInfo.unsupportedIdentifier)
                Assert.Ignore("no hardware identifier available on this machine");

            var props = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.Android);
            foreach (var kv in props)
                Assert.AreNotEqual(uid, kv.Value, $"props[{kv.Key}] carries the hardware identifier");
        }

        [Test]
        public void CollectGameLaunchProperties_Android_OtherPropertiesMatchDesktop()
        {
            // Android adds nothing platform-specific any more, so apart from the
            // platform name its properties are the same as any other platform's.
            var android = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.Android);
            var desktop = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.WindowsPlayer);

            CollectionAssert.AreEquivalent(desktop.Keys, android.Keys);
            foreach (var key in desktop.Keys)
            {
                if (key == "platform") continue;
                Assert.AreEqual(desktop[key], android[key], $"props[{key}] changed");
            }
            Assert.AreEqual("Android", android["platform"]);
        }

        [Test]
        public void CollectGameLaunchProperties_iOS_OtherPropertiesMatchDesktopPlusScreenScale()
        {
            var ios = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.IPhonePlayer);
            var desktop = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.WindowsPlayer);

            // screen_scale is the only iOS-specific key left, and only when the DPI is known.
            var expected = new List<string>(desktop.Keys);
            if (desktop.ContainsKey("screen_dpi")) expected.Add("screen_scale");
            CollectionAssert.AreEquivalent(expected, ios.Keys);

            foreach (var key in desktop.Keys)
            {
                if (key == "platform") continue;
                Assert.AreEqual(desktop[key], ios[key], $"props[{key}] changed");
            }
            Assert.AreEqual("iOS", ios["platform"]);
        }

        [Test]
        public void CollectGameLaunchProperties_ScreenScale_AbsentOutsideIOS()
        {
            Assert.IsFalse(DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.Android)
                .ContainsKey("screen_scale"));
            Assert.IsFalse(DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.WindowsPlayer)
                .ContainsKey("screen_scale"));
        }

        // -----------------------------------------------------------------
        // PlatformName mapping: collapse Player/Editor variants to OS name
        // -----------------------------------------------------------------

        [TestCase(RuntimePlatform.WindowsPlayer, "Windows")]
        [TestCase(RuntimePlatform.WindowsEditor, "Windows")]
        [TestCase(RuntimePlatform.OSXPlayer, "macOS")]
        [TestCase(RuntimePlatform.OSXEditor, "macOS")]
        [TestCase(RuntimePlatform.LinuxPlayer, "Linux")]
        [TestCase(RuntimePlatform.LinuxEditor, "Linux")]
        [TestCase(RuntimePlatform.IPhonePlayer, "iOS")]
        [TestCase(RuntimePlatform.Android, "Android")]
        public void CollectGameLaunchProperties_Platform_MapsToLaymanName(
            RuntimePlatform input, string expected)
        {
            var props = DeviceCollector.CollectGameLaunchProperties(input);
            Assert.AreEqual(expected, props["platform"]);
        }

        [Test]
        public void CollectGameLaunchProperties_Platform_UnmappedFallsBackToEnumName()
        {
            // Console / unsupported targets must not be silently dropped.
            var props = DeviceCollector.CollectGameLaunchProperties(RuntimePlatform.WebGLPlayer);
            Assert.AreEqual("WebGLPlayer", props["platform"]);
        }

        // -----------------------------------------------------------------
        // isEditor: distinguishes dev runs from production player traffic
        // -----------------------------------------------------------------

        [TestCase(true)]
        [TestCase(false)]
        public void CollectGameLaunchProperties_IsEditor_ReflectsOverride(bool isEditor)
        {
            var props = DeviceCollector.CollectGameLaunchProperties(
                isEditorOverride: isEditor);
            Assert.AreEqual(isEditor, props["is_editor"]);
        }
    }
}
