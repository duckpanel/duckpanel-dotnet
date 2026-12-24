using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Duckpanel.Unity.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;

namespace Duckpanel.Unity.Tests
{
    public class LinkerPreserveTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void GameAnonymousTypes(bool stripAnonymousTypes)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
            try
            {
                foreach (var name in new[] { "Game", "Other", "UnityChan", "Systems", "UnityEngine", "UnityEditor",
                                             "Unity", "Unity.Foo", "System", "System.Core", "mscorlib", "netstandard",
                                             "Duckpanel", "Duckpanel.Unity", "mscorlib.Foo", "netstandard.Foo" })
                    File.WriteAllText(Path.Combine(folder.FullName, name + ".dll"), "");

                var xml = LinkerPreserve.Generate(folder.FullName, stripAnonymousTypes);
                var sdk = xml.Elements("assembly").Single(a => (string)a.Attribute("fullname") == "Duckpanel");
                Assert.That((string)sdk.Attribute("preserve"), Is.EqualTo("all"));
                var types = xml.Descendants("type").ToArray();
                Assert.That(types.Select(t => (string)t.Parent.Attribute("fullname")),
                    Is.EquivalentTo(stripAnonymousTypes ? Array.Empty<string>() : new[] { "Game", "Other", "UnityChan", "Systems" }));
                foreach (var type in types)
                {
                    Assert.That((string)type.Attribute("fullname"), Is.EqualTo("<>f__AnonymousType*"));
                    Assert.That((string)type.Attribute("preserve"), Is.EqualTo("all"));
                }
            }
            finally
            {
                folder.Delete(true);
            }
        }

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
