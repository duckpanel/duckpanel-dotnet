using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace Duckpanel.Unity.Tests
{
    public class FrameTests
    {
        private TcpListener server;
        private DuckpanelClient client;
        private DuckpanelBehaviour behaviour;
        private string directory;
        private double now;
        private int frame;

        private void Start(bool frames = true, bool hangs = true)
        {
            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            directory = Path.Combine(UnityEngine.Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            now = 2000;
            frame = 0;
            client = new DuckpanelClient("key", new DuckpanelOptions
            {
                StorageDirectory = directory,
                Endpoint = "http://" + server.LocalEndpoint,
                UtcNow = () => DateTimeOffset.UnixEpoch,
                MonotonicClock = () => now,
                Performance = new PerformanceOptions { Frames = frames, Hangs = hangs },
                FlushInterval = TimeSpan.FromMinutes(10)
            });
            behaviour = DuckpanelBehaviour.Attach(client);
            behaviour.DebuggerAttached = () => false;
            client.Screen("Arena");
            client.SaveAndFlush();
        }

        [TearDown]
        public void Stop()
        {
            server.Stop();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            UnityEngine.Object.DestroyImmediate(behaviour.gameObject);
            Directory.Delete(directory, true);
        }

        private void Tick(int ms)
        {
            now += ms;
            behaviour.Tick(client.MonotonicNow(), ++frame);
        }

        private string Flush()
        {
            client.SaveAndFlush();
            return File.ReadAllText(Directory.GetFiles(directory, "*.json").Single()).Replace("\\", "");
        }

        [Test]
        public void RecordsSceneBucketsAndHang()
        {
            Start();
            Tick(0);
            Tick(16);
            Tick(17);
            Tick(700);
            var saved = Flush();
            StringAssert.Contains("\"$frame_stats\"", saved);
            StringAssert.Contains("\"$scene\":\"Arena\"", saved);
            StringAssert.Contains("\"$buckets\":[0,0,0,2,0,0,0,0,0,0,0,0,1,0,0,0]", saved);
            StringAssert.Contains("\"$hang\"", saved);
            StringAssert.Contains("\"$duration_ms\":700", saved);
        }

        [TestCase("gap")]
        [TestCase("pause")]
        [TestCase("focus")]
        [TestCase("editor")]
        [TestCase("debugger")]
        public void SkipsUnobservedTimeThenRecordsNextFrame(string reason)
        {
            Start();
            Tick(0);
            switch (reason)
            {
                case "gap": frame++; break;
                case "pause": behaviour.OnApplicationPause(true); break;
                case "focus": behaviour.OnApplicationFocus(false); break;
                case "editor": behaviour.EditorPauseChanged(PauseState.Paused); break;
                case "debugger": behaviour.DebuggerAttached = () => true; break;
            }
            Tick(2000);
            if (reason == "pause") behaviour.OnApplicationPause(false);
            if (reason == "focus") behaviour.OnApplicationFocus(true);
            if (reason == "editor") behaviour.EditorPauseChanged(PauseState.Unpaused);
            if (reason == "pause" || reason == "focus" || reason == "editor") Tick(2000);
            Tick(16);
            var saved = Flush();
            StringAssert.DoesNotContain("$hang", saved);
            StringAssert.Contains("\"$buckets\":[0,0,0,1,0,0,0,0,0,0,0,0,0,0,0,0]", saved);
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        public void MeasuresIndependently(bool frames, bool hangs)
        {
            Start(frames, hangs);
            Tick(0);
            Tick(700);
            var saved = Flush();
            Assert.AreEqual(frames, saved.Contains("$frame_stats"));
            Assert.AreEqual(hangs, saved.Contains("$hang"));
        }

        [Test]
        public void DisposedClientSkipsTick()
        {
            Start();
            Tick(0);
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            behaviour.DebuggerAttached = () => throw new InvalidOperationException();
            Assert.DoesNotThrow(() => Tick(2000));
        }

        [Test]
        public void OrdinaryFramesDoNotAllocate()
        {
            Start();
            Tick(0);
            Tick(16);
            Assert.That(() =>
            {
                for (int i = 0; i < 1000; i++) Tick(16);
            }, Is.Not.AllocatingGCMemory());

            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 100000; i++) Tick(16);
            timer.Stop();
            UnityEngine.Debug.Log($"{timer.Elapsed.TotalMilliseconds / 100:F4} µs per frame");
        }
    }
}
