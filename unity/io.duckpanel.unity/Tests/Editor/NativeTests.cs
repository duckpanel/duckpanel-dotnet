using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace Duckpanel.Unity.Tests
{
    public class NativeTests
    {
        private class Fake : NativeCrashes.IPlugin
        {
            internal Func<string, int> Load = _ => 1;
            internal int Installs, Stops, Main, Contexts, Samples;
            public int Install(string path) { Installs++; return Load(path); }
            public void Uninstall() => Stops++;
            public void SetMain() => Main++;
            public void Context(byte[] data) => Contexts++;
            public string Sample() { Samples++; return null; }
        }

        private Fake fake;
        private DuckpanelOptions options;
        private DuckpanelClient client;
        private DuckpanelBehaviour host;
        private HttpListener server;
        private List<string> warnings;
        private string directory;
        private string Crash => Path.Combine(directory, "native.crash");
        private NativeCrashes native;
        private double now;

        [SetUp]
        public void Setup()
        {
            fake = new Fake();
            warnings = new List<string>();
            directory = Directory.CreateDirectory(Path.Combine(UnityEngine.Application.temporaryCachePath,
                Guid.NewGuid().ToString("N"))).FullName;
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            string url = "http://" + socket.LocalEndpoint + "/";
            socket.Stop();
            server = new HttpListener();
            server.Prefixes.Add(url);
            server.Start();
            now = 0;
            options = new DuckpanelOptions
            {
                Endpoint = url, StorageDirectory = directory, Logger = warnings.Add,
                MonotonicClock = () => now, FlushAt = 1
            };
        }

        private void Start(bool player = true, Architecture? architecture = null)
        {
            native = new NativeCrashes(fake, player, architecture);
            client = native.Init("key", options, (key, o) => new DuckpanelClient(key, o));
            host = DuckpanelBehaviour.Attach(client, false, native);
            client.SaveAndFlush();
        }

        [TearDown]
        public void Stop()
        {
            server.Close();
            if (host) UnityEngine.Object.DestroyImmediate(host.gameObject);
            client?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(directory, true);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void FailedInstallStillDelivers(int failure)
        {
            fake.Load = _ => failure switch
            {
                1 => throw new DllNotFoundException(),
                2 => throw new EntryPointNotFoundException(),
                3 => throw new InvalidOperationException(),
                _ => 0
            };
            Start();
            Assert.IsNull(options.CrashContext);
            Assert.IsNull(options.NativeSampler);
            Assert.IsNull(native.Watchdog);
            client.Track("still-delivered");
            StringAssert.Contains("still-delivered", Receive());
            CollectionAssert.AreEqual(new[] { "duckpanel: native crash capture unavailable" }, warnings);
        }

        private string Receive()
        {
            var request = server.GetContextAsync();
            Assert.IsTrue(request.Wait(5000));
            var context = request.Result;
            using var reader = new StreamReader(new GZipStream(context.Request.InputStream, CompressionMode.Decompress));
            string body = reader.ReadToEnd();
            context.Response.StatusCode = 200;
            context.Response.Close();
            return body;
        }

        private void AssertNoMoreRequests()
        {
            var request = server.GetContextAsync();
            Assert.IsTrue(client.FlushAsync().Wait(5000));
            Assert.IsFalse(request.IsCompleted);
        }

        private static string Record => "duckpanel-native 1\nsignal 11\ncode 1\ntime " +
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "\ncontext 2\n{}\n";

        [TestCase(true)]
        [TestCase(false)]
        public void StoredConsentControlsRecovery(bool enabled)
        {
            options.OptOutByDefault = true;
            var previous = new DuckpanelClient("key", options);
            if (enabled) previous.OptIn();
            else previous.OptOut();
            previous.DisposeAsync().AsTask().GetAwaiter().GetResult();
            File.WriteAllText(Crash, Record);
            var rotated = Path.Combine(directory, "native.prev");
            var hang = Path.Combine(directory, "hang.json");
            if (!enabled)
            {
                File.WriteAllText(rotated, Record);
                File.WriteAllText(hang, "saved");
            }
            Start();
            Assert.AreEqual(enabled ? 1 : 0, fake.Installs);
            if (enabled)
            {
                var body = Receive();
                StringAssert.Contains("SIGSEGV", body);
                Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(body, @"\$mechanism").Count);
            }
            else Assert.AreEqual("", File.ReadAllText(Crash));
            Assert.IsFalse(File.Exists(rotated));
            Assert.IsFalse(File.Exists(hang));
            AssertNoMoreRequests();
        }

        [Test]
        public void RotationAndConsent()
        {
            File.WriteAllText(Crash, "previous");
            string previous = null;
            fake.Load = path =>
            {
                previous = File.ReadAllText(Path.Combine(directory, "native.prev"));
                return path == Crash && !File.Exists(path) ? 1 : 0;
            };
            Start();
            Assert.AreEqual("previous", previous);
            Assert.Greater(fake.Contexts, 0);
            File.WriteAllText(Crash, "active");
            var hang = Path.Combine(directory, "hang.json");
            File.WriteAllText(hang, "saved");
            client.OptOut();
            client.SaveAndFlush();
            Assert.AreEqual(1, fake.Stops);
            Assert.IsFalse(File.Exists(hang));
            Assert.AreEqual("", File.ReadAllText(Crash));
            File.WriteAllText(Crash, Record);
            string seen = null;
            fake.Load = path => { seen = File.ReadAllText(path); return 1; };
            client.OptIn();
            client.SaveAndFlush();
            Assert.AreEqual("", seen);
            Assert.AreEqual(2, fake.Installs);
            Assert.IsFalse(File.Exists(Path.Combine(directory, "native.prev")));
            AssertNoMoreRequests();
        }

        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, true)]
        public void Inactive(bool player, bool capture, bool optedOut)
        {
            Assert.IsFalse(NativeCrashes.Player);
            options.CaptureErrors = capture;
            options.OptOutByDefault = optedOut;
            File.WriteAllText(Crash, "stale");
            Start(player);
            if (!capture || optedOut) Assert.AreEqual("", File.ReadAllText(Crash));
            host.Tick(0, 1);
            Assert.AreEqual(0, fake.Installs + fake.Main + fake.Contexts + fake.Samples + fake.Stops);
            Assert.IsNull(native.Watchdog);
            if (!optedOut) return;
            client.OptIn();
            client.SaveAndFlush();
            Assert.AreEqual(1, fake.Installs);
            Assert.IsNotNull(native.Watchdog);
        }

        [Test]
        public void BeatsWithoutAllocations()
        {
            Start();
            Assert.AreEqual(0, fake.Main);
            host.Tick(0, 1);
            host.Tick(16, 2);
            Assert.That(() =>
            {
                for (int i = 3; i < 1003; i++) host.Tick(i * 16, i);
            }, Is.Not.AllocatingGCMemory());
            Assert.AreEqual(1, fake.Main);
        }

        [Test]
        public void SuspendsUntilActive()
        {
            Start();
            foreach (Action<bool> pause in new Action<bool>[] {
                host.OnApplicationPause, value => host.OnApplicationFocus(!value),
                value => host.EditorPauseChanged(value ? PauseState.Paused : PauseState.Unpaused) })
            {
                pause(true);
                Assert.IsTrue(native.Watchdog.Paused);
                pause(false);
                Assert.IsFalse(native.Watchdog.Paused);
            }
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.IsNull(native.Watchdog);
        }

        [Test]
        public void MacPlayerOnly()
        {
            var importer = (PluginImporter)AssetImporter.GetAtPath(
                "Packages/io.duckpanel.unity/Plugins/macOS/libduckpanel.dylib");
            Assert.IsFalse(importer.GetCompatibleWithEditor());
            Assert.IsFalse(importer.GetCompatibleWithAnyPlatform());
            Assert.IsTrue(importer.GetCompatibleWithPlatform(BuildTarget.StandaloneOSX));
            foreach (var target in new[] { BuildTarget.Android, BuildTarget.iOS, BuildTarget.WebGL,
                BuildTarget.StandaloneLinux64, BuildTarget.StandaloneWindows, BuildTarget.StandaloneWindows64 })
                Assert.IsFalse(importer.GetCompatibleWithPlatform(target), target.ToString());
        }

        [Test]
        public void IosPlayerOnly()
        {
            var importer = (PluginImporter)AssetImporter.GetAtPath(
                "Packages/io.duckpanel.unity/Plugins/iOS/duckpanel_native.c");
            Assert.IsNotNull(importer);
            Assert.IsFalse(importer.GetCompatibleWithEditor());
            Assert.IsFalse(importer.GetCompatibleWithAnyPlatform());
            Assert.IsTrue(importer.GetCompatibleWithPlatform(BuildTarget.iOS));
            foreach (var target in new[] { BuildTarget.StandaloneOSX, BuildTarget.Android, BuildTarget.WebGL,
                BuildTarget.StandaloneLinux64, BuildTarget.StandaloneWindows, BuildTarget.StandaloneWindows64 })
                Assert.IsFalse(importer.GetCompatibleWithPlatform(target), target.ToString());
        }

        [Test]
        public void AndroidPlayerOnly()
        {
            var importer = (PluginImporter)AssetImporter.GetAtPath(
                "Packages/io.duckpanel.unity/Plugins/Android/duckpanel_native.c");
            Assert.IsNotNull(importer);
            Assert.IsFalse(importer.GetCompatibleWithEditor());
            Assert.IsFalse(importer.GetCompatibleWithAnyPlatform());
            Assert.IsTrue(importer.GetCompatibleWithPlatform(BuildTarget.Android));
            foreach (var target in new[] { BuildTarget.StandaloneOSX, BuildTarget.iOS, BuildTarget.WebGL,
                BuildTarget.StandaloneLinux64, BuildTarget.StandaloneWindows, BuildTarget.StandaloneWindows64 })
                Assert.IsFalse(importer.GetCompatibleWithPlatform(target), target.ToString());
        }

        [Test]
        public void AndroidPlayerBinding()
        {
            Assert.AreEqual("__Internal", NativeCrashes.Binding(false, false, false, true));
            Assert.IsNull(NativeCrashes.Binding(true, false, false, true));
        }

        private sealed class AndroidFake : Fake, NativeCrashes.IAndroidPlugin
        {
            public bool HasJni { get; set; } = true;
            public Func<int> ReadPid = () => 123;
            public int Pid => ReadPid();
            public long Inode(string path) => path == "ok" ? 42 : throw new EntryPointNotFoundException();
            public ExitRecord Lookup(int pid, long start) => new ExitRecord { Time = start };
        }

        [Test]
        public void AndroidJniVersionDefine()
        {
            var path = AssetDatabase.GetAssetPath(AssetDatabase.LoadMainAssetAtPath(
                "Packages/io.duckpanel.unity/Runtime/Duckpanel.Unity.asmdef"));
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
            var json = File.ReadAllText(Path.Combine(package.resolvedPath, "Runtime/Duckpanel.Unity.asmdef"));
            StringAssert.IsMatch(@"\{[^{}]*""com\.unity\.modules\.androidjni""[^{}]*""1\.0\.0""[^{}]*""DUCKPANEL_ANDROIDJNI""", json);
        }

        [Test]
        public void MissingJniKeepsNativeCapture()
        {
            fake = new AndroidFake { HasJni = false };
            options.Logger = message => { warnings.Add(message); throw new InvalidOperationException(); };
            Start();
            Assert.IsNull(options.ProcessId);
            Assert.IsNull(options.ExitRecord);
            Assert.AreEqual(42, options.Inode("ok"));
            Assert.IsNotNull(options.CrashContext);
            Assert.AreEqual(1, fake.Installs);
            client.OptOut();
            client.OptIn();
            client.SaveAndFlush();
            Assert.AreEqual(2, fake.Installs);
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains("com.unity.modules.androidjni", warnings[0]);
        }

        [Test]
        public void FailedPidWarnsOnce()
        {
            fake = new AndroidFake { ReadPid = () => throw new InvalidOperationException() };
            Start();
            Assert.IsNotNull(client);
            Assert.IsNull(options.ProcessId);
            Assert.IsNull(options.ExitRecord);
            Assert.IsNull(options.Inode);
            CollectionAssert.AreEqual(new[] { "duckpanel: native crash capture unavailable" }, warnings);
        }

        [TestCase(Architecture.Arm64, true)]
        [TestCase(Architecture.Arm, false)]
        [TestCase(Architecture.X64, false)]
        public void AndroidHooks(Architecture architecture, bool samples)
        {
            fake = new AndroidFake();
            Start(architecture: architecture);
            Assert.AreEqual(123, options.ProcessId);
            Assert.AreEqual(42, options.Inode("ok"));
            Assert.AreEqual(99, options.ExitRecord(1, 99).Time);
            Assert.IsNotNull(options.CrashContext);
            Assert.AreEqual(samples, options.NativeSampler != null);
            client.OptOut();
            client.OptIn();
            client.SaveAndFlush();
            Assert.AreEqual(samples, native.Watchdog != null);
            host.Tick(0, 1);
            Assert.AreEqual(samples ? 1 : 0, fake.Main);
            Assert.IsNull(options.Inode("missing"));
            Assert.IsNull(options.Inode("missing"));
            CollectionAssert.AreEqual(new[] { "duckpanel: native crash capture unavailable" }, warnings);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void NoAndroidHooks(bool player)
        {
            if (!player) fake = new AndroidFake();
            Start(player);
            Assert.IsNull(options.ProcessId);
            Assert.IsNull(options.Inode);
            Assert.IsNull(options.ExitRecord);
        }

        [Test]
        public void TraceStopsAfterOverflowByte()
        {
            int total = 0;
            AndroidExitRecords.CopyTrace(count =>
            {
                Assert.Greater(count, 0);
                total += count;
                Assert.LessOrEqual(total, 8388609);
                return count;
            });
            Assert.AreEqual(8388609, total);
            int calls = 0;
            AndroidExitRecords.CopyTrace(count => ++calls == 1 ? 3 : -1);
            Assert.AreEqual(2, calls);
        }

        [TestCase(false, true, false, "__Internal")]
        [TestCase(false, false, true, "duckpanel")]
        [TestCase(true, true, false, null)]
        [TestCase(true, false, true, null)]
        [TestCase(false, false, false, null)]
        public void BindingPerBuild(bool editor, bool ios, bool osx, string library)
        {
            Assert.AreEqual(library, NativeCrashes.Binding(editor, ios, osx));
            Assert.IsFalse(NativeCrashes.Player);
        }
    }
}
