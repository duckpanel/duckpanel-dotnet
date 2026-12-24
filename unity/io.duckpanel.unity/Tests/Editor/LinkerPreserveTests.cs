using System;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;

namespace Duckpanel.Unity.Tests
{
    public class LinkerPreserveTests
    {
        [Test]
        public void PreservesDuckpanelAssembly()
        {
            var type = TypeCache.GetTypesDerivedFrom<IUnityLinkerProcessor>()
                .SingleOrDefault(t => t.FullName == "Duckpanel.Unity.Editor.LinkerPreserve");
            Assert.That(type, Is.Not.Null, "Unity did not discover the Duckpanel linker processor");
            var processor = (IUnityLinkerProcessor)Activator.CreateInstance(type);
            var xml = XDocument.Load(processor.GenerateAdditionalLinkXmlFile(null, default));
            Assert.That(xml.Element("linker").Elements("assembly").Any(a =>
                (string)a.Attribute("fullname") == "Duckpanel" && (string)a.Attribute("preserve") == "all"));
        }
    }
}
