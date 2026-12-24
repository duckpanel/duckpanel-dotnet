using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEngine;

namespace Duckpanel.Unity.Tests
{
    public class LogTests
    {
        private TcpListener server;
        private DuckpanelClient client;
        private DuckpanelBehaviour behaviour;
        private string path;

        private void Start(bool logs = true, bool errors = true)
        {
            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var key = Guid.NewGuid().ToString("N");
            using var hash = SHA256.Create();
            var file = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))) + ".json";
            path = Path.Combine(Application.persistentDataPath, "duckpanel", file);
            client = new DuckpanelClient(key, new DuckpanelOptions
            {
                CaptureErrors = errors,
                AttachLogs = logs,
                StorageDirectory = Path.GetDirectoryName(path),
                Endpoint = "http://" + server.LocalEndpoint,
                FlushInterval = TimeSpan.FromMinutes(10),
                RequestTimeout = TimeSpan.FromSeconds(5)
            });
            behaviour = DuckpanelBehaviour.Attach(client);
            Assert.IsFalse(client.HasOptedOut());
            Assert.IsNotNull(behaviour.LogHandler);
        }

        [TearDown]
        public void Stop()
        {
            server.Stop();
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (behaviour) UnityEngine.Object.DestroyImmediate(behaviour.gameObject);
            File.Delete(path);
        }

        [Test]
        public void UnhandledReportIncludesTheExceptionAndItsStack()
        {
            Start();
            behaviour.LogHandler("hello", "", LogType.Log);
            behaviour.LogHandler("warning", "ignored", LogType.Warning);
            behaviour.LogHandler("Exception: bad", "Player.Move ()\r\n\nGame.Tick ()\n", LogType.Exception);

            var attachment = client.Held.Single();
            var saved = File.ReadAllText(path);
            StringAssert.Contains("$attachments", saved);
            StringAssert.Contains(attachment.Key, saved);
            using var gzip = new GZipStream(new MemoryStream(attachment.Value.Bytes), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            Assert.AreEqual("hello\nwarning\nException: bad\nPlayer.Move ()\nGame.Tick ()", reader.ReadToEnd());
        }

        [Test]
        public void ErrorsStillReportWithLogsOff()
        {
            Start(logs: false);
            behaviour.LogHandler("Exception: bad", "Player.Move ()", LogType.Exception);
            StringAssert.Contains("$error", File.ReadAllText(path));
            Assert.IsEmpty(client.LogRing);
            Assert.IsEmpty(client.Held);
        }

        [TestCase(LogType.Exception)]
        [TestCase(LogType.Error)]
        [TestCase(LogType.Assert)]
        public void LogsWithoutErrorCaptureRecordStacksOnly(LogType kind)
        {
            Start(errors: false);
            behaviour.LogHandler("bad", "Player.Move ()", kind);
            CollectionAssert.AreEqual(new[] { "bad", "Player.Move ()" }, client.LogRing);
            Assert.IsFalse(File.Exists(path) && File.ReadAllText(path).Contains("$error"));
        }

        [Test]
        public void OptedOutRecordsNothing()
        {
            Start();
            client.OptOut();
            Assert.IsTrue(client.HasOptedOut());
            behaviour.LogHandler("Exception: bad", "Player.Move ()", LogType.Exception);
            Assert.IsEmpty(client.LogRing);
            Assert.IsEmpty(client.Held);
        }
    }
}
