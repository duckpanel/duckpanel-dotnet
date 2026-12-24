using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;
using UnityEngine;

namespace Duckpanel.Unity.Editor
{
    internal sealed class LinkerPreserve : IUnityLinkerProcessor
    {
        public int callbackOrder => 0;

        // Older versions of IUnityLinkerProcessor require both callbacks.
        public void OnBeforeRun(BuildReport report, UnityLinkerBuildPipelineData data) { }
        public void OnAfterRun(BuildReport report, UnityLinkerBuildPipelineData data) { }

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            // The JSON writer reads anonymous payload properties through reflection.
            var project = Path.GetDirectoryName(Application.dataPath);
            var directory = Directory.CreateDirectory(Path.Combine(project, "Library", "Duckpanel"));
            var path = Path.Combine(directory.FullName, "link.xml");
#if DUCKPANEL_STRIP_ANONYMOUS_TYPES
            const bool stripAnonymousTypes = true;
#else
            const bool stripAnonymousTypes = false;
#endif
#if UNITY_6000_0_OR_NEWER
            Generate(null, stripAnonymousTypes, report).Save(path);
#else
#pragma warning disable CS0618 // Obsolete on some older editors, still the only list on others.
            Generate(data?.inputDirectory, stripAnonymousTypes, report).Save(path);
#pragma warning restore CS0618
#endif
            return path;
        }

        internal static XElement Generate(string inputDirectory, bool stripAnonymousTypes, BuildReport report = null)
        {
            var linker = new XElement("linker", new XElement("assembly",
                new XAttribute("fullname", "Duckpanel"), new XAttribute("preserve", "all")));
            if (stripAnonymousTypes) return linker;

            var files = Directory.Exists(inputDirectory)
                ? Directory.EnumerateFiles(inputDirectory, "*.dll") : Enumerable.Empty<string>();
            // Unity 6 can call us before it stages the player DLLs.
            if (report != null)
            {
#if UNITY_2022_2_OR_NEWER
                var buildFiles = report.GetFiles();
#else
                var buildFiles = report.files;
#endif
                files = files.Concat(buildFiles
                    .Where(f => f.role == "ManagedLibrary" || f.role == "DependentManagedLibrary")
                    .Select(f => f.path).Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
            }

            foreach (var name in files.Select(Path.GetFileNameWithoutExtension).Distinct())
            {
                var root = name.Split('.')[0];
                if (root == "System" || root == "Unity" || root == "UnityEngine" || root == "UnityEditor" ||
                    root == "mscorlib" || root == "netstandard" || root == "Duckpanel") continue;

                linker.Add(new XElement("assembly", new XAttribute("fullname", name),
                    new XElement("type", new XAttribute("fullname", "<>f__AnonymousType*"),
                        new XAttribute("preserve", "all"))));
            }
            return linker;
        }
    }
}
