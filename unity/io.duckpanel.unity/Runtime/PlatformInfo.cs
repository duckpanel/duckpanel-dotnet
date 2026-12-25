using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using UnityEngine;

[assembly: InternalsVisibleTo("Duckpanel.Unity.Tests")]

namespace Duckpanel.Unity
{
    internal sealed class PlatformInfo
    {
        internal RuntimePlatform Platform;
        internal bool Mobile => Platform is RuntimePlatform.IPhonePlayer or RuntimePlatform.Android;
        internal string OperatingSystem, Version, Model, Stamp;
        internal int Width, Height;
        internal bool Development;

        // Snapshot Unity APIs on the thread calling Init.
        internal static PlatformInfo Read() => new PlatformInfo
        {
            Platform = Application.platform,
            OperatingSystem = SystemInfo.operatingSystem,
            Version = Application.version,
            Stamp = Application.isEditor ? null : Resources.Load<TextAsset>("DuckpanelRelease")?.text,
            Model = SystemInfo.deviceModel,
            Width = Screen.width,
            Height = Screen.height,
            Development = Debug.isDebugBuild
        };

        internal DuckpanelOptions Configure(DuckpanelOptions options)
        {
            bool editor = Platform is RuntimePlatform.OSXEditor or RuntimePlatform.WindowsEditor
                or RuntimePlatform.LinuxEditor;
            var copy = options.WithDefaults(Version ?? "", editor || Development ? "development" : "production");
            if (!string.IsNullOrEmpty(Stamp)) copy.Release ??= Stamp;
            copy.Platform = Platform switch
            {
                RuntimePlatform.IPhonePlayer => "ios",
                RuntimePlatform.Android => "android",
                RuntimePlatform.OSXEditor or RuntimePlatform.OSXPlayer => "macos",
                RuntimePlatform.WindowsEditor or RuntimePlatform.WindowsPlayer => "windows",
                RuntimePlatform.LinuxEditor or RuntimePlatform.LinuxPlayer => "linux",
                RuntimePlatform.WebGLPlayer => "webgl",
                _ => "unity"
            };
            // Take the release before any build number, API level or architecture.
            copy.OsVersion = Regex.Match(OperatingSystem ?? "", @"\b[0-9]+(?:\.[0-9]+)*\b").Value;
            if (Model != SystemInfo.unsupportedIdentifier) copy.DeviceModel = Model;
            if (Width > 0 && Height > 0) copy.Screen = $"{Width}x{Height}";
            return copy;
        }
    }
}
