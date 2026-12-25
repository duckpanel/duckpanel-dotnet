using System.IO;
using Duckpanel.Unity.Editor;
using UnityEditor;
using NUnit.Framework;
using UnityEngine;

namespace Duckpanel.Unity.Tests
{
    public class PlatformTests
    {
        [TestCase(BuildTarget.Android, "1.2 (34)")]
        [TestCase(BuildTarget.iOS, "1.2 (35)")]
        [TestCase(BuildTarget.tvOS, "1.2 (36)")]
        [TestCase(BuildTarget.StandaloneOSX, "1.2 (37)")]
        [TestCase(BuildTarget.StandaloneWindows64, null)]
        public void StampUsesTargetBuildNumber(BuildTarget target, string expected)
        {
            Assert.AreEqual(expected, ReleaseStamp.Text(target, "1.2", () => 34, () => "35", () => "36", () => "37"));
        }

        [Test]
        public void EmptyBuildNumberOmitsStamp()
        {
            Assert.IsNull(ReleaseStamp.Text(BuildTarget.iOS, "1.2", null, () => "", null, null));
        }

        [Test]
        public void StampExistsOnlyDuringBuild()
        {
            try
            {
                ReleaseStamp.Write("1.2 (34)");
                Assert.AreEqual("1.2 (34)", Resources.Load<TextAsset>("DuckpanelRelease").text);
            }
            finally { ReleaseStamp.Cleanup(); }
            Assert.IsFalse(File.Exists(ReleaseStamp.Asset));
            Assert.IsFalse(File.Exists(ReleaseStamp.Asset + ".meta"));
            Assert.IsFalse(Directory.Exists(ReleaseStamp.Root));
            Assert.IsFalse(File.Exists(ReleaseStamp.Root + ".meta"));
        }

        [TestCase("1.2 (34)", null, "1.2 (34)")]
        [TestCase("1.2 (34)", "custom", "custom")]
        [TestCase(null, null, null)]
        [TestCase("", null, null)]
        public void ReleaseDefaultsToStamp(string stamp, string option, string expected)
        {
            var info = new PlatformInfo { Stamp = stamp, Version = "1.2" };
            Assert.AreEqual(expected, info.Configure(new DuckpanelOptions { Release = option }).Release);
        }

        [TestCase(RuntimePlatform.IPhonePlayer, "iPhone OS 17.4.1", "ios", "17.4.1", false, "production")]
        [TestCase(RuntimePlatform.Android, "Android OS 14 / API-34 (UP1A)", "android", "14", true, "development")]
        [TestCase(RuntimePlatform.OSXEditor, "Mac OS X 14.5 (23F79)", "macos", "14.5", false, "development")]
        [TestCase(RuntimePlatform.WindowsEditor, "Windows 11 (10.0.22631) 64bit", "windows", "11", false, "development")]
        [TestCase(RuntimePlatform.LinuxEditor, "Linux 6.8.0-31-generic x86_64", "linux", "6.8.0", false, "development")]
        public void AutomaticProperties(RuntimePlatform target, string os, string platform,
            string version, bool development, string environment)
        {
            var info = new PlatformInfo
            {
                Platform = target, OperatingSystem = os, Version = "4.2", Model = "Device42",
                Width = 1080, Height = 1920, Development = development
            };
            var options = info.Configure(new DuckpanelOptions());
            var props = DuckpanelClient.AutomaticProperties(options);
            Assert.AreEqual(platform, props["$platform"]);
            Assert.AreEqual(platform, props["$os"]);
            Assert.AreEqual(version, props["$os_version"]);
            Assert.AreEqual("4.2", props["$app_version"]);
            Assert.AreEqual("Device42", props["$device_model"]);
            Assert.AreEqual("1080x1920", props["$screen"]);
            Assert.AreEqual(environment, options.Environment);
        }

        [Test]
        public void ExplicitOptionsOverrideEditorDefaults()
        {
            var info = new PlatformInfo { Platform = RuntimePlatform.OSXEditor, Version = "4.2" };
            var options = info.Configure(new DuckpanelOptions { AppVersion = "custom", Environment = "production" });
            Assert.AreEqual("custom", DuckpanelClient.AutomaticProperties(options)["$app_version"]);
            Assert.AreEqual("production", options.Environment);
        }

        [Test]
        public void UnknownValuesAreOmitted()
        {
            var props = DuckpanelClient.AutomaticProperties(new PlatformInfo
                { Platform = RuntimePlatform.Android, OperatingSystem = "unknown" }.Configure(new DuckpanelOptions()));
            foreach (var key in new[] { "$app_version", "$os_version", "$device_model", "$screen" })
                Assert.IsFalse(props.ContainsKey(key), key);
        }
    }
}
