using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Duckpanel.Unity.Editor
{
    [InitializeOnLoad]
    internal sealed class ReleaseStamp : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        internal const string Root = "Assets/DuckpanelGeneratedRelease";
        const string Folder = Root + "/Resources";
        internal const string Asset = Folder + "/DuckpanelRelease.txt";

        static ReleaseStamp() => EditorApplication.delayCall += CleanupWhenIdle;

        // Failed builds can skip postprocessing.
        static void CleanupWhenIdle()
        {
            if (BuildPipeline.isBuildingPlayer) EditorApplication.delayCall += CleanupWhenIdle;
            else Cleanup();
        }

        internal static string Text(BuildTarget target, string version, Func<int> android,
            Func<string> ios, Func<string> tvos, Func<string> macos)
        {
            var build = target switch
            {
                BuildTarget.Android => android().ToString(System.Globalization.CultureInfo.InvariantCulture),
                BuildTarget.iOS => ios(),
                BuildTarget.tvOS => tvos(),
                BuildTarget.StandaloneOSX => macos(),
                _ => null
            };
            return string.IsNullOrEmpty(build) ? null : $"{version} ({build})";
        }

        internal static void Write(string stamp)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Asset, stamp);
            AssetDatabase.ImportAsset(Asset, ImportAssetOptions.ForceSynchronousImport);
        }

        internal static void Cleanup()
        {
            if (File.Exists(Asset)) AssetDatabase.DeleteAsset(Asset);
            foreach (var folder in new[] { Folder, Root })
                if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0)
                    AssetDatabase.DeleteAsset(folder);
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            Cleanup();
            var stamp = Text(report.summary.platform, PlayerSettings.bundleVersion,
                () => PlayerSettings.Android.bundleVersionCode, () => PlayerSettings.iOS.buildNumber,
                () => PlayerSettings.tvOS.buildNumber, () => PlayerSettings.macOS.buildNumber);
            if (stamp == null) return;
            EditorApplication.delayCall += CleanupWhenIdle;
            Write(stamp);
        }

        public void OnPostprocessBuild(BuildReport report) => Cleanup();
    }
}
