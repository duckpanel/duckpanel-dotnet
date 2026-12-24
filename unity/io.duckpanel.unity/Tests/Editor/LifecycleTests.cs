using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace Duckpanel.Unity.Tests
{
    public class LifecycleTests
    {
        private TcpListener server;
        private DuckpanelClient client;
        private DuckpanelBehaviour behaviour;
        private DateTimeOffset now;
        private string path;

        [SetUp]
        public void Start() => Start(true, false);

        private void Start(bool errors, bool console)
        {
            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            now = DateTimeOffset.UtcNow;
            var key = Guid.NewGuid().ToString("N");
            using var hash = SHA256.Create();
            var file = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))) + ".json";
            path = Path.Combine(Application.persistentDataPath, "duckpanel", file);
            client = new DuckpanelClient(key, new DuckpanelOptions
            {
                CaptureErrors = errors,
                CaptureConsole = console,
                StorageDirectory = Path.GetDirectoryName(path),
                Endpoint = "http://" + server.LocalEndpoint,
                UtcNow = () => now,
                FlushInterval = TimeSpan.FromMinutes(10),
                RequestTimeout = TimeSpan.FromSeconds(5)
            });
            behaviour = DuckpanelBehaviour.Attach(client);
            Assert.IsNotNull(behaviour);
        }

        [TearDown]
        public void Stop()
        {
            server.Stop();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (behaviour) UnityEngine.Object.DestroyImmediate(behaviour.gameObject);
            File.Delete(path);
        }

        [TestCase("OperationCanceledException")]
        [TestCase("System.OperationCanceledException")]
        [TestCase("TaskCanceledException")]
        [TestCase("System.Threading.Tasks.TaskCanceledException")]
        public void CancellationDoesNotReport(string type)
        {
            behaviour.LogHandler(type + ": canceled", "Player.Move ()", LogType.Exception);
            Assert.IsFalse(File.Exists(path) && File.ReadAllText(path).Contains("$error"));
        }

        [TestCase("Player.Move")]
        [TestCase("Board.Reset")]
        public void WorkerExceptionPersistsOneAppFirstReport(string site)
        {
            var stack = "Duckpanel.Unity.Log.Handle () (at Packages/sdk.cs:1)\n" +
                site + " () (at Assets/Player.cs:42)\nGame.Tick ()\n" +
                "System.Run () (at <0x00000>:0)\nGame.Start () (at Assets/Game.cs:0)";
            Task.Run(() => behaviour.LogHandler("InvalidOperationException: bad: state", stack,
                LogType.Exception)).GetAwaiter().GetResult();

            var state = (Dictionary<string, object>)Json.Read(File.ReadAllText(path));
            var outbox = (List<object>)state["Outbox"];
            Assert.AreEqual(1, outbox.Count);
            var saved = (string)((Dictionary<string, object>)outbox[0])["Body"];
            Assert.AreEqual(1, Regex.Matches(saved, @"\$error""").Count);
            StringAssert.Contains("\"$error_type\":\"InvalidOperationException\"", saved);
            StringAssert.Contains("\"$error_message\":\"bad: state\"", saved);
            StringAssert.Contains("\"$handled\":false", saved);
            StringAssert.Contains("\"$fatal\":false", saved);
            StringAssert.Contains("\"$mechanism\":\"exception\"", saved);
            StringAssert.Contains("\"$frames\":[{\"function\":\"" + site +
                "\",\"file\":\"Assets/Player.cs\",\"line\":42,\"in_app\":true}," +
                "{\"function\":\"Game.Tick\",\"in_app\":true}," +
                "{\"function\":\"System.Run\",\"file\":\"<0x00000>\",\"in_app\":false}," +
                "{\"function\":\"Game.Start\",\"file\":\"Assets/Game.cs\",\"in_app\":true}]", saved);
        }

        [Test]
        public void ConsoleRequiresOptIn()
        {
            behaviour.LogHandler("failure", "", LogType.Error);
            Assert.IsFalse(File.Exists(path) && File.ReadAllText(path).Contains("$error"));
            Stop();
            Start(true, true);
            behaviour.LogHandler("failure", "", LogType.Error);
            StringAssert.Contains("$error", File.ReadAllText(path));
        }

        [Test]
        public void DisabledErrorsRegisterNothing()
        {
            Stop();
            Start(false, true);
            Assert.IsNull(behaviour.LogHandler);
        }

        [TestCase("pause")]
        [TestCase("focus")]
        [TestCase("quit")]
        public void SavesBatchBeforeReturningAndStartsDelivery(string signal)
        {
            client.Track("queued");
            StringAssert.Contains("\"Outbox\":[]", File.ReadAllText(path));
            var accept = server.AcceptTcpClientAsync();
            if (signal == "pause") behaviour.OnApplicationPause(true);
            else if (signal == "focus") behaviour.OnApplicationFocus(false);
            else behaviour.OnApplicationQuit();

            var saved = File.ReadAllText(path);
            StringAssert.Contains("\"Pending\":[]", saved);
            StringAssert.Contains("queued", saved);
            Assert.IsTrue(accept.Wait(3000));
            using var connection = accept.Result;
            connection.ReceiveTimeout = 3000;
            Assert.AreEqual('P', (char)connection.GetStream().ReadByte());
        }

        [TestCase(30, false)]
        [TestCase(31, true)]
        public void ResumeRespectsIdleBoundary(int minutes, bool renewed)
        {
            client.Track("before");
            behaviour.OnApplicationPause(true);
            now = now.AddMinutes(minutes);
            behaviour.OnApplicationPause(false);
            client.Track("after");
            behaviour.OnApplicationPause(true);
            var sessions = Regex.Matches(File.ReadAllText(path).Replace("\\", ""), "\\$session_id\":\"([^\"]+)");
            Assert.AreEqual(2, sessions.Count);
            Assert.AreEqual(renewed, sessions[0].Groups[1].Value != sessions[1].Groups[1].Value);
        }

        [Test]
        public void ClosedClientIgnoresCallbacks()
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            File.Delete(path);
            behaviour.OnApplicationPause(true);
            behaviour.OnApplicationFocus(false);
            behaviour.OnApplicationQuit();
            Assert.IsFalse(File.Exists(path));
            Assert.IsFalse(server.Pending());
        }
    }
}
