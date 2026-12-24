using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Duckpanel.Unity.Editor;
using NUnit.Framework;
using UnityEditor;

namespace Duckpanel.Unity.Tests
{
    public class SymbolUploadIosTests
    {
        private const string Token = "fixture-secret";
        private const string Url = "https://symbols.example.test/base";
        private string root, project;
        private readonly List<string> logs = new List<string>();

        [SetUp]
        public void SetUp()
        {
            logs.Clear();
            string template;
            try
            {
                template = Path.Combine(BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.iOS, BuildOptions.None),
                    "Trampoline", "Unity-iPhone.xcodeproj", "project.pbxproj");
            }
            catch (Exception)
            {
                template = null;
            }
            if (template == null || !File.Exists(template)) Assert.Ignore("iOS build module not installed");
            root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            project = Path.Combine(root, "Unity-iPhone.xcodeproj", "project.pbxproj");
            Directory.CreateDirectory(Path.GetDirectoryName(project));
            File.Copy(template, project);
        }

        [TearDown]
        public void TearDown()
        {
            if (root != null && Directory.Exists(root)) Directory.Delete(root, true);
            foreach (string line in logs)
            {
                StringAssert.StartsWith("duckpanel: ", line);
                StringAssert.DoesNotContain(Token, line);
            }
        }

        private void PostProcess(string token = Token, string enabled = null, string url = Url) =>
            SymbolUploadIos.Run(root, key => key switch
            {
                "DUCKPANEL_UPLOAD_TOKEN" => token,
                "DUCKPANEL_URL" => url,
                "DUCKPANEL_UPLOAD_SYMBOLS" => enabled,
                _ => null
            }, (line, warning) => logs.Add(line));

        private int ScriptPhases() =>
            Regex.Matches(File.ReadAllText(project), @"isa = PBXShellScriptBuildPhase;").Count;

        private string Copied => Path.Combine(root, "Duckpanel", "upload-symbols.sh");

        [Test]
        public void OnePhaseAfterTwoRuns()
        {
            int before = ScriptPhases();
            PostProcess();
            Assert.AreEqual("duckpanel: Xcode will upload dSYMs to " + Url, logs.Single());
            PostProcess();
            Assert.AreEqual("duckpanel: Xcode upload phase already present; its URL is unchanged", logs.Last());
            Assert.AreEqual(2, logs.Count);
            Assert.AreEqual(before + 1, ScriptPhases());
            Assert.IsNotNull(SymbolUploadIos.FindPhase(root));
            Assert.AreEqual(1, Regex.Matches(File.ReadAllText(project),
                Regex.Escape("name = \"" + SymbolUploadIos.PhaseName + "\";")).Count);
        }

        [Test]
        public void Disabled()
        {
            byte[] before = File.ReadAllBytes(project);
            PostProcess(Token, "FALSE");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(project));
            Assert.IsFalse(File.Exists(Copied));
            Assert.IsEmpty(logs);
        }

        [Test]
        public void NoToken()
        {
            byte[] before = File.ReadAllBytes(project);
            PostProcess(" ");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(project));
            Assert.IsFalse(File.Exists(Copied));
            Assert.AreEqual("duckpanel: no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded", logs.Single());
        }

        [Test]
        public void TokenNeverWritten()
        {
            PostProcess();
            string written = File.ReadAllText(project);
            StringAssert.DoesNotContain(Token, written);
            StringAssert.DoesNotContain(Token, File.ReadAllText(Copied));
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                StringAssert.DoesNotContain(Token, File.ReadAllText(file));
            StringAssert.Contains(Url, written);
            StringAssert.Contains("Duckpanel/upload-symbols.sh", written);
            StringAssert.Contains("|| true", written);
            StringAssert.Contains(SymbolUploadIos.PhaseName, written);
        }

        [Test]
        public void UrlQuoted()
        {
            const string url = "http://127.0.0.1:1/a'b$(x)";
            PostProcess(Token, null, url);
            string line = Regex.Matches(File.ReadAllText(project), @"shellScript = ""((?:[^""\\]|\\.)*)"";")
                .Cast<Match>().Select(m => Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1"))
                .Single(l => l.Contains("upload-symbols.sh"));
            StringAssert.Contains("'http://127.0.0.1:1/a'\\''b$(x)'", line);

            // Run the phase line with a stub uploader and an x on PATH that would leave a marker.
            string bin = Path.Combine(root, "bin"), marker = Path.Combine(root, "marker"), args = Path.Combine(root, "args");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "x"), "#!/bin/sh\ntouch \"" + marker + "\"\n");
            File.WriteAllText(Copied, "printf '%s' \"$1\" > \"" + args + "\"\n");
            var info = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardInput = true };
            info.Environment["PROJECT_DIR"] = root;
            info.Environment["PATH"] = bin + ":/bin:/usr/bin";
            using (var chmod = System.Diagnostics.Process.Start("/bin/chmod", "+x \"" + Path.Combine(bin, "x") + "\""))
                chmod.WaitForExit();
            using (var process = System.Diagnostics.Process.Start(info))
            {
                process.StandardInput.Write(line + "\n");
                process.StandardInput.Close();
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode);
            }
            Assert.AreEqual(url, File.ReadAllText(args));
            Assert.IsFalse(File.Exists(marker), "$(x) ran");
        }

        [Test]
        public void DefaultUrl()
        {
            PostProcess(Token, null, null);
            StringAssert.Contains("https://ingest.duckpanel.io", File.ReadAllText(project));
        }

        [Test]
        public void ScriptCopied()
        {
            PostProcess();
            string source = Path.Combine(UnityEditor.PackageManager.PackageInfo
                .FindForAssembly(typeof(SymbolUploadIos).Assembly).resolvedPath, "Editor", "upload-symbols.sh");
            CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(Copied));
        }
    }
}
