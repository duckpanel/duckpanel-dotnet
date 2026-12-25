using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Duckpanel.Unity.Editor
{
    // Xcode makes an iOS build's dSYMs after Unity is done, so this adds a Run Script phase that uploads them.
    // The token is read again from Xcode's environment by the script and is never written here.
    internal sealed class SymbolUploadIos : IPostprocessBuildWithReport
    {
        internal const string PhaseName = "Upload dSYMs to duckpanel";
        private const string Folder = "Duckpanel";
        private const string Script = "upload-symbols.sh";

        public int callbackOrder => 1000;

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.iOS) return;
            Run(report.summary.outputPath, Environment.GetEnvironmentVariable,
                (line, warning) =>
                {
                    if (warning) Debug.LogWarning(line);
                    else Debug.Log(line);
                }, LineMapBuild.Mapped(report));
        }

        internal static void MarkMap(string xcode, bool mapped)
        {
            string marker = Path.Combine(xcode, Folder, "line-map.sha256");
            if (File.Exists(marker)) File.Delete(marker);
            string map = Path.Combine(xcode, "Il2CppOutputProject/Source/il2cppOutput/Symbols/LineNumberMappings.json");
            if (!mapped || !File.Exists(map)) return;
            using var file = File.OpenRead(map);
            using var sha = System.Security.Cryptography.SHA256.Create();
            Directory.CreateDirectory(Path.Combine(xcode, Folder));
            File.WriteAllText(marker, BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant());
        }

        internal static void Run(string xcode, Func<string, string> env, Action<string, bool> logger, bool mapped = false)
        {
            try { MarkMap(xcode, mapped); }
            catch { logger("duckpanel: could not update IL2CPP line map marker", true); }
            try
            {
                if (string.Equals(env("DUCKPANEL_UPLOAD_SYMBOLS"), "false", StringComparison.OrdinalIgnoreCase))
                    return;
                if (string.IsNullOrWhiteSpace(env("DUCKPANEL_UPLOAD_TOKEN")))
                {
                    logger("duckpanel: no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded", false);
                    return;
                }

                string url = env("DUCKPANEL_URL");
                if (string.IsNullOrWhiteSpace(url)) url = "https://ingest.duckpanel.io";
                string package = UnityEditor.PackageManager.PackageInfo
                    .FindForAssembly(typeof(SymbolUploadIos).Assembly).resolvedPath;
                Directory.CreateDirectory(Path.Combine(xcode, Folder));
                File.Copy(Path.Combine(package, "Editor", Script), Path.Combine(xcode, Folder, Script), true);

                var project = new Project(xcode);
                string target = project.Call<string>("GetUnityMainTargetGuid");
                if (project.Phase(target) != null)
                {
                    logger("duckpanel: Xcode upload phase already present; its URL is unchanged", false);
                    return;
                }
                // The URL is single-quoted for the shell; it is not secret. "|| true": never fail the build.
                string line = $"/bin/sh \"$PROJECT_DIR/{Folder}/{Script}\" '{url.Replace("'", "'\\''")}' || true";
                project.Call<string>("AddShellScriptBuildPhase", target, PhaseName, "/bin/sh", line);
                project.Save();
                logger("duckpanel: Xcode will upload dSYMs to " + url, false);
            }
            catch (Exception e)
            {
                logger("duckpanel: symbol upload unavailable (" + e.GetType().Name + ")", true);
            }
        }

        internal static string FindPhase(string xcode)
        {
            var project = new Project(xcode);
            return project.Phase(project.Call<string>("GetUnityMainTargetGuid"));
        }

        // UnityEditor.iOS.Xcode.PBXProject through reflection: the iOS module that holds it may not be installed,
        // and this assembly must still compile without it.
        private sealed class Project
        {
            private readonly object project;
            private readonly string path;

            internal Project(string xcode)
            {
                Type type = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType("UnityEditor.iOS.Xcode.PBXProject", false))
                    .FirstOrDefault(t => t != null)
                    ?? Type.GetType("UnityEditor.iOS.Xcode.PBXProject, UnityEditor.iOS.Extensions.Xcode", true);
                path = (string)type.GetMethod("GetPBXProjectPath", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { xcode });
                project = Activator.CreateInstance(type);
                Call<object>("ReadFromFile", path);
            }

            internal T Call<T>(string name, params string[] args) =>
                (T)project.GetType().GetMethod(name, args.Select(_ => typeof(string)).ToArray())
                    .Invoke(project, args.Cast<object>().ToArray());

            internal string Phase(string target)
            {
                var phases = project.GetType().GetMethod("GetAllBuildPhasesForTarget")
                    .Invoke(project, new object[] { target }) as IEnumerable<string>;
                return phases?.FirstOrDefault(phase => Call<string>("GetBuildPhaseName", phase) == PhaseName);
            }

            internal void Save() => Call<object>("WriteToFile", path);
        }
    }
}
