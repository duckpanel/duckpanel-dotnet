using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using UnityEngine.SceneManagement;

namespace Duckpanel.Unity.Tests
{
    public class SceneTests
    {
        private TcpListener server;
        private DuckpanelClient client;
        private DuckpanelBehaviour behaviour;
        private string directory;
        private double now;

        private void Start(bool early = false, bool late = false, bool enabled = true)
        {
            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            directory = Path.Combine(UnityEngine.Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            now = 2000;
            client = new DuckpanelClient("key", new DuckpanelOptions
            {
                StorageDirectory = directory,
                Endpoint = "http://" + server.LocalEndpoint,
                UtcNow = () => DateTimeOffset.UnixEpoch,
                MonotonicClock = () => now,
                Performance = new PerformanceOptions { AppStart = enabled, ScreenLoad = enabled },
                FlushInterval = TimeSpan.FromMinutes(10)
            });
            // Scene changes require the worker's sampling decision. Keep early attach unsynchronized.
            if (!early) client.SaveAndFlush();
            if (early)
            {
                behaviour = DuckpanelBehaviour.CreateEarlyHost();
                behaviour.SinceStartMs = () => 812;
                if (late)
                {
                    behaviour.Tick(0, 1);
                    behaviour.Tick(0, 2);
                    behaviour.SinceStartMs = () => 999;
                }
            }
            var attached = DuckpanelBehaviour.Attach(client);
            if (early) Assert.AreSame(behaviour, attached);
            behaviour = attached;
            behaviour.DebuggerAttached = () => false;
        }

        [TearDown]
        public void Stop()
        {
            server.Stop();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (behaviour) UnityEngine.Object.DestroyImmediate(behaviour.gameObject);
            Directory.Delete(directory, true);
        }

        private string Flush()
        {
            client.SaveAndFlush();
            return string.Join("", Directory.GetFiles(directory, "*.json").Select(File.ReadAllText)).Replace("\\", "");
        }

        [Test]
        public void ErrorsFollowActiveSceneAndIncludeScreenCrumb()
        {
            var scene = SceneManager.GetActiveScene();
            var previousName = scene.name;
            try
            {
                scene.name = "Lobby";
                Start();
                behaviour.LogHandler("Exception: first", "Game.Start ()", UnityEngine.LogType.Exception);
                StringAssert.Contains("\"$screen_name\":\"Lobby\"", Flush());
                behaviour.SceneChanged("Arena", 10);
                behaviour.LogHandler("InvalidOperationException: second", "Game.Play ()", UnityEngine.LogType.Exception);
                var saved = Flush();
                StringAssert.Contains("\"$screen_name\":\"Arena\"", saved);
                StringAssert.Contains("\"kind\":\"screen\",\"message\":\"Arena\"", saved);
            }
            finally
            {
                scene.name = previousName;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LoadsLatestSceneAfterDrawing(bool replace)
        {
            Start();
            if (replace) behaviour.SceneChanged("Lobby", 9);
            now += 7;
            behaviour.SceneChanged("Arena", 10);
            behaviour.Tick(now + 4, 10);
            StringAssert.DoesNotContain("$screen_load", Flush());
            behaviour.Tick(now + 23, 11);
            var saved = Flush();
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(saved, @"\$screen_load").Count);
            StringAssert.Contains("\"$duration_ms\":23", saved);
            StringAssert.Contains("\"$screen_name\":\"Arena\"", saved);
            StringAssert.DoesNotContain("$app_start", saved);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SkipsDisabledOrInactiveSceneLoad(bool inactive)
        {
            Start(enabled: inactive);
            if (inactive) behaviour.OnApplicationFocus(false);
            behaviour.SceneChanged("Arena", 10);
            if (inactive) behaviour.OnApplicationFocus(true);
            behaviour.Tick(now + 23, 11);
            behaviour.Tick(now + 39, 12);
            StringAssert.DoesNotContain("$screen_load", Flush());
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        public void ColdStartOnceEvenWithLateAttach(bool late, bool enabled)
        {
            Start(early: true, late: late, enabled: enabled);
            if (!late)
            {
                behaviour.Tick(now, 1);
                StringAssert.DoesNotContain("$app_start", Flush());
                behaviour.Tick(now + 16, 2);
            }
            var saved = Flush();
            if (enabled)
            {
                StringAssert.Contains("\"$start_kind\":\"cold\"", saved);
                StringAssert.Contains("\"$duration_ms\":812", saved);
            }
            behaviour.Tick(now + 32, 3);
            behaviour.Tick(now + 48, 4);
            Assert.AreEqual(enabled ? 1 : 0, System.Text.RegularExpressions.Regex.Matches(Flush(), @"\$app_start").Count);
        }

        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void WarmStartOnlyOnMobileWhenEnabled(bool mobile, bool enabled)
        {
            Start(enabled: enabled);
            behaviour.Mobile = mobile;
            behaviour.FrameCount = () => 20;
            behaviour.OnApplicationPause(true);
            behaviour.OnApplicationPause(false);
            behaviour.Tick(now + 31, 21);
            var saved = Flush();
            Assert.AreEqual(mobile && enabled, saved.Contains("$app_start"));
            if (!mobile || !enabled) return;
            StringAssert.Contains("\"$start_kind\":\"warm\"", saved);
            StringAssert.Contains("\"$duration_ms\":31", saved);
        }
    }
}
