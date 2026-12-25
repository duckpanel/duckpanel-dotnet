using System;
using System.Collections.Generic;
using Duckpanel.Unity.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Duckpanel.Unity.Tests
{
    public class LineMapArgumentTests
    {
        string args, original;
        int writes;
        readonly List<string> warnings = new List<string>();
        LineMapArgument map;

        LineMapArgument Create() => new LineMapArgument(() => args, value =>
        {
            writes++;
            args = value;
        }, warnings.Add, "Duckpanel.Test.LineMap.");

        [SetUp]
        public void SetUp()
        {
            original = PlayerSettings.GetAdditionalIl2CppArgs();
            args = "";
            writes = 0;
            warnings.Clear();
            map = Create();
        }

        [TearDown]
        public void TearDown()
        {
            map.Restore();
            if (PlayerSettings.GetAdditionalIl2CppArgs() != original)
                PlayerSettings.SetAdditionalIl2CppArgs(original);
        }

        [Test]
        public void FailedHookRestoresAndWarnsOnce()
        {
            map = new LineMapArgument(() => args, value =>
            {
                args = value;
                if (value != "") throw new Exception("private");
            }, warnings.Add, "Duckpanel.Test.LineMap.");
            map.Guard(() => map.Apply("failed", true));
            Assert.False(map.Pending);
            Assert.AreEqual("", args);
            CollectionAssert.AreEqual(new[] { "duckpanel: could not enable IL2CPP line mapping" }, warnings);
        }

        [Test]
        public void SaveRestoresOnlyWhenIdle()
        {
            map.Apply("save", true);
            LineMapSave.BeforeSave(true, map);
            Assert.True(map.Pending);
            LineMapSave.BeforeSave(false, map);
            Assert.False(map.Pending);
            Assert.AreEqual("", args);
        }

        [Test]
        public void MappingSurvivesRestoreForOneBuild()
        {
            map.Apply("current", true);
            map.Restore();
            Assert.True(Create().Mapped("current"));
            Assert.False(Create().Mapped("next"));
            args = "--emit-source-mapping";
            Assert.True(Create().Mapped("next"));
        }

        [TestCase("", "--emit-source-mapping")]
        [TestCase(" --foo ", " --foo  --emit-source-mapping")]
        [TestCase("--emit-source-mapping-extra", "--emit-source-mapping-extra --emit-source-mapping")]
        public void AddsOnceAndRestoresAfterReload(string before, string after)
        {
            args = before;
            Assert.True(map.Apply("a", true));
            Assert.False(map.Apply("a", true));
            Assert.AreEqual(1, writes);
            Assert.AreEqual(after, args);
            // Discard all managed state. Only SessionState and the simulated setting survive.
            map = Create();
            map.Restore();
            Assert.AreEqual(before, args);
            Assert.False(map.Pending);
            Assert.IsEmpty(warnings);
        }

        [Test]
        public void ExistingArgumentIsUnowned()
        {
            args = "--foo\t--emit-source-mapping --bar";
            Assert.False(map.Apply("a", true));
            Assert.False(map.Pending);
            Assert.Zero(writes);
        }

        [Test]
        public void ConsecutiveEnabledBuildsRestoreAndReapply()
        {
            args = "--developer";
            Assert.True(map.Apply("first", true));
            Assert.True(map.Apply("second", true));
            Assert.AreEqual(3, writes);
            Assert.AreEqual("--developer --emit-source-mapping", args);
            map.Restore();
            Assert.AreEqual("--developer", args);
            Assert.False(map.Pending);
            Assert.IsEmpty(warnings);
        }

        [Test]
        public void PreprocessRestoresBeforeProjectSettingsSave()
        {
            var hook = new LineMapBuild();
            var argument = LineMapBuild.Argument;
            Assert.False(argument.Pending);
            try
            {
                PlayerSettings.SetAdditionalIl2CppArgs("--developer");
                Assert.True(argument.Apply("failed", true));
                Assert.AreEqual(int.MinValue, hook.callbackOrder);
                ((IPreprocessBuildWithReport)hook).OnPreprocessBuild(null);
                Assert.AreEqual("--developer", PlayerSettings.GetAdditionalIl2CppArgs());
                Assert.False(argument.Pending);
            }
            finally
            {
                argument.Restore();
            }
        }

        [TestCase(BuildTarget.StandaloneOSX, ScriptingImplementation.IL2CPP, false, true)]
        [TestCase(BuildTarget.iOS, ScriptingImplementation.IL2CPP, false, true)]
        [TestCase(BuildTarget.Android, ScriptingImplementation.IL2CPP, false, true)]
        [TestCase(BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, false, false)]
        [TestCase(BuildTarget.StandaloneOSX, ScriptingImplementation.Mono2x, false, false)]
        [TestCase(BuildTarget.Android, ScriptingImplementation.IL2CPP, true, false)]
        public void NeedsMappingForTarget(BuildTarget target, ScriptingImplementation backend,
            bool methodFileLineNumber, bool expected)
        {
            Assert.AreEqual(expected, LineMapBuild.NeedsMapping(target, _ => backend, _ => methodFileLineNumber));
        }

        [TestCase(BuildTarget.StandaloneOSX, ScriptingImplementation.IL2CPP, true, true)]
        [TestCase(BuildTarget.iOS, ScriptingImplementation.IL2CPP, true, true)]
        [TestCase(BuildTarget.Android, ScriptingImplementation.IL2CPP, true, true)]
        [TestCase(BuildTarget.Android, ScriptingImplementation.IL2CPP, false, false)]
        [TestCase(BuildTarget.StandaloneOSX, ScriptingImplementation.Mono2x, true, false)]
        [TestCase(BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, true, false)]
        public void FileLineStackTracesCountAsMapped(BuildTarget target, ScriptingImplementation backend,
            bool methodFileLineNumber, bool expected)
        {
            Assert.AreEqual(expected, LineMapBuild.MappedBySettings(target, _ => backend, _ => methodFileLineNumber));
        }

        [Test]
        public void MacServerUsesServerSettings()
        {
            Assert.True(LineMapBuild.NeedsMapping(BuildTarget.StandaloneOSX, named =>
            {
                Assert.AreEqual(NamedBuildTarget.Server, named);
                return ScriptingImplementation.IL2CPP;
            }, named =>
            {
                Assert.AreEqual(NamedBuildTarget.Server, named);
                return false;
            }, true));
        }

        [Test]
        public void NextBuildRestoresEvenWhenDisabled()
        {
            map.Apply("a", true);
            map.Apply("b", false);
            Assert.AreEqual("", args);
            Assert.False(map.Pending);
        }

        [Test]
        public void LeavesChangedArgumentsAndWarnsOnce()
        {
            map.Apply("a", true);
            args = "--changed";
            map.Restore();
            map.Restore();
            Assert.AreEqual("--changed", args);
            CollectionAssert.AreEqual(new[] { "duckpanel: IL2CPP arguments changed during the build; left as they are" }, warnings);
        }

        [Test]
        public void SetterFailureWarnsOnceAndClearsMarker()
        {
            map.Apply("a", true);
            map = new LineMapArgument(() => args, _ => throw new Exception(), warnings.Add, "Duckpanel.Test.LineMap.");
            Assert.DoesNotThrow(map.Restore);
            map.Restore();
            Assert.AreEqual(1, warnings.Count);
            Assert.False(map.Pending);
        }

        [TestCase("6000.0.0f1", null, "token", null, true)]
        [TestCase("2022.3.45f1", null, "token", null, false)]
        [TestCase("2022.3.45f1", "TRUE", "token", null, true)]
        [TestCase("6000.7.1f1", "False", "token", null, false)]
        [TestCase("6000.0", null, " ", null, false)]
        [TestCase("6000.0", null, "token", "FALSE", false)]
        [TestCase("6000.bad", null, "token", null, false)]
        public void Enabled(string version, string lineMap, string token, string symbols, bool expected)
        {
            string Env(string key) => key == "DUCKPANEL_UPLOAD_LINE_MAP" ? lineMap :
                key == "DUCKPANEL_UPLOAD_TOKEN" ? token : key == "DUCKPANEL_UPLOAD_SYMBOLS" ? symbols : null;
            Assert.AreEqual(expected, LineMapArgument.Enabled(Env, version));
        }
    }
}
