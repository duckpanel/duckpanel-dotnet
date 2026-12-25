using System;
using System.Globalization;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;
using UnityEngine;

namespace Duckpanel.Unity.Editor
{
    internal sealed class LineMapArgument
    {
        const string Flag = "--emit-source-mapping";
        readonly Func<string> get;
        readonly Action<string> set, warn;
        readonly string prefix;

        internal LineMapArgument(Func<string> get, Action<string> set, Action<string> warn, string prefix)
        {
            this.get = get;
            this.set = set;
            this.warn = warn;
            this.prefix = prefix;
        }

        internal static bool Enabled(Func<string, string> env, string unityVersion)
        {
            if (string.Equals(env("DUCKPANEL_UPLOAD_SYMBOLS"), "false", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(env("DUCKPANEL_UPLOAD_TOKEN"))) return false;
            var option = env("DUCKPANEL_UPLOAD_LINE_MAP");
            if (bool.TryParse(option, out var enabled)) return enabled;
            var parts = unityVersion?.Split('.');
            return parts != null && parts.Length >= 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && major >= 6000;
        }

        // The build id doubles as the marker. No managed state is needed after a reload.
        string Build => SessionState.GetString(prefix + "Build", "");
        internal bool Pending => Build.Length != 0;

        internal bool Apply(string build, bool enabled)
        {
            if (Build == build) return false;
            Restore();
            if (!enabled) return false;
            var original = get() ?? "";
            foreach (var arg in original.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                if (arg == Flag || arg == "\"" + Flag + "\"") return false;

            var next = original.Length == 0 ? Flag : original + " " + Flag;
            SessionState.SetString(prefix + "Original", original);
            SessionState.SetString(prefix + "Applied", next);
            SessionState.SetString(prefix + "Build", build);
            set(next);
            return true;
        }

        internal void Restore()
        {
            string warning = null;
            try
            {
                if (!Pending) return;
                try
                {
                    if (get() == SessionState.GetString(prefix + "Applied", ""))
                        set(SessionState.GetString(prefix + "Original", ""));
                    else
                        warning = "duckpanel: IL2CPP arguments changed during the build; left as they are";
                }
                finally
                {
                    SessionState.EraseString(prefix + "Build");
                    SessionState.EraseString(prefix + "Original");
                    SessionState.EraseString(prefix + "Applied");
                }
            }
            catch (Exception e)
            {
                warning = "duckpanel: could not restore IL2CPP arguments: " + e.Message;
            }
            if (warning != null)
            {
                try { warn(warning); }
                catch { } // Even a failing log handler must not interrupt saving or shutdown.
            }
        }
    }

    [InitializeOnLoad]
    internal sealed class LineMapBuild : IUnityLinkerProcessor, IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        internal static LineMapArgument Argument => new LineMapArgument(
            PlayerSettings.GetAdditionalIl2CppArgs, PlayerSettings.SetAdditionalIl2CppArgs,
            Debug.LogWarning, "Duckpanel.LineMap.");

        static LineMapBuild()
        {
            EditorApplication.quitting += Argument.Restore;
            AssemblyReloadEvents.beforeAssemblyReload += Argument.Restore;
            if (!BuildPipeline.isBuildingPlayer) Argument.Restore();
            else if (Argument.Pending) EditorApplication.delayCall += RestoreWhenIdle;
        }

        static void RestoreWhenIdle()
        {
            if (!BuildPipeline.isBuildingPlayer) Argument.Restore();
            else if (Argument.Pending) EditorApplication.delayCall += RestoreWhenIdle;
        }

        internal static bool NeedsMapping(BuildTarget target, Func<NamedBuildTarget, ScriptingImplementation> backend,
            Func<NamedBuildTarget, bool> hasFileLines, bool server = false)
        {
            if (target != BuildTarget.StandaloneOSX && target != BuildTarget.iOS && target != BuildTarget.Android)
                return false;
            var named = target == BuildTarget.StandaloneOSX && server
                ? NamedBuildTarget.Server
                : NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
            return backend(named) == ScriptingImplementation.IL2CPP && !hasFileLines(named);
        }

        static bool HasFileLines(NamedBuildTarget named)
        {
#if UNITY_2023_1_OR_NEWER
            return PlayerSettings.GetIl2CppStacktraceInformation(named) == Il2CppStacktraceInformation.MethodFileLineNumber;
#else
            const string method = "GetIl2CppStacktraceInformation";
            var getter = typeof(PlayerSettings).GetMethod(method, new[] { typeof(NamedBuildTarget) })
                ?? typeof(PlayerSettings).GetMethod(method, new[] { typeof(BuildTargetGroup) });
            if (getter == null) return false;
            object key = getter.GetParameters()[0].ParameterType == typeof(NamedBuildTarget) ? (object)named : named.ToBuildTargetGroup();
            return getter.Invoke(null, new[] { key }).ToString() == "MethodFileLineNumber";
#endif
        }

        public int callbackOrder => int.MinValue;

        // A failed build can leave the flag in memory until Unity saves settings after preprocess.
        public void OnPreprocessBuild(BuildReport report) => Argument.Restore();
        public void OnBeforeRun(BuildReport report, UnityLinkerBuildPipelineData data) { }
        public void OnAfterRun(BuildReport report, UnityLinkerBuildPipelineData data) { }
        public void OnPostprocessBuild(BuildReport report) => Argument.Restore();

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            var summary = report.summary;
            var id = summary.buildStartedAt.Ticks.ToString(CultureInfo.InvariantCulture);
            if (Argument.Apply(id, LineMapArgument.Enabled(Environment.GetEnvironmentVariable, Application.unityVersion)
                && NeedsMapping(summary.platform, PlayerSettings.GetScriptingBackend, HasFileLines,
                    summary.platform == BuildTarget.StandaloneOSX &&
                    EditorUserBuildSettings.standaloneBuildSubtarget == StandaloneBuildSubtarget.Server)))
            {
                EditorApplication.delayCall += RestoreWhenIdle;
                Debug.Log("duckpanel: IL2CPP line map on (--emit-source-mapping added for this build)");
            }
            return null;
        }
    }

    internal sealed class LineMapSave : AssetModificationProcessor
    {
        static string[] OnWillSaveAssets(string[] paths)
        {
            if (!BuildPipeline.isBuildingPlayer) LineMapBuild.Argument.Restore();
            return paths;
        }
    }
}
