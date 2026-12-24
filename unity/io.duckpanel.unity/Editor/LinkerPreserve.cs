using System.IO;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;

namespace Duckpanel.Unity.Editor
{
    internal sealed class LinkerPreserve : IUnityLinkerProcessor
    {
        public int callbackOrder => 0;

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            // The JSON writer reads anonymous payload properties through reflection.
            var directory = Directory.CreateDirectory("Library/Duckpanel");
            var path = Path.Combine(directory.FullName, "link.xml");
            File.WriteAllText(path, "<linker><assembly fullname=\"Duckpanel\" preserve=\"all\"/></linker>");
            return path;
        }
    }
}
