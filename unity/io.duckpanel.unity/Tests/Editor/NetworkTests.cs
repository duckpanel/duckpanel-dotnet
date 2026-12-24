using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;

namespace Duckpanel.Unity.Tests
{
    public class NetworkTests
    {
        private HttpListener server;
        private string url, directory;
        private DuckpanelClient previous;
        private double now;

        [SetUp]
        public void SetUp()
        {
            previous = DuckpanelUnity.Client;
            DuckpanelUnity.Client = null;
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            url = "http://" + socket.LocalEndpoint;
            socket.Stop();
            server = new HttpListener();
            server.Prefixes.Add(url + "/");
            server.Start();
            directory = Path.Combine(Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            now = 0;
        }

        private void Start(bool network = true, bool optedOut = false)
        {
            DuckpanelUnity.Client = new DuckpanelClient("key", new DuckpanelOptions
            {
                StorageDirectory = directory,
                Endpoint = url + "/ingest",
                MonotonicClock = () => now,
                UtcNow = () => DateTimeOffset.UnixEpoch,
                Performance = new PerformanceOptions { Network = network },
                OptOutByDefault = optedOut,
                FlushInterval = TimeSpan.FromMinutes(10)
            });
            DuckpanelUnity.Client.SaveAndFlush();
        }

        [TearDown]
        public void TearDown()
        {
            server.Close();
            var client = DuckpanelUnity.Client;
            DuckpanelUnity.Client = previous;
            client?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }

        private string Flush()
        {
            DuckpanelUnity.Client.SaveAndFlush();
            return File.ReadAllText(Directory.GetFiles(directory, "*.json").Single()).Replace("\\", "");
        }

        private static IEnumerator Until(Func<bool> done)
        {
            const int maxFrames = 100_000;
            for (int i = 0; i < maxFrames && !done(); i++) yield return null;
            Assert.IsTrue(done(), $"Request did not complete within {maxFrames} frames");
        }

        private IEnumerator Get(string path, bool dispose = false)
        {
            var incoming = server.GetContextAsync();
            using var request = UnityWebRequest.Get(url + path);
            var operation = DuckpanelUnity.Send(request);
            Assert.AreSame(request, operation.webRequest);
            AsyncOperation completed = null;
            UnityWebRequest.Result result = default;
            long code = 0;
            string body = null;
            operation.completed += op =>
            {
                result = request.result;
                code = request.responseCode;
                body = request.downloadHandler.text;
                if (dispose) request.Dispose();
                completed = op;
            };
            yield return Until(() => incoming.IsCompleted);
            now += 20;
            var response = incoming.Result.Response;
            response.StatusCode = 503;
            response.Close(System.Text.Encoding.UTF8.GetBytes("busy"), false);
            yield return Until(() => completed != null);
            Assert.AreSame(operation, completed);
            Assert.AreEqual(UnityWebRequest.Result.ProtocolError, result);
            Assert.AreEqual(503, code);
            Assert.AreEqual("busy", body);
        }

        [UnityTest]
        public IEnumerator MeasuresBeforeGameDisposesRequest()
        {
            Start();
            yield return Get("/users/123?token=x", true);
            var saved = Flush();
            StringAssert.Contains("\"$network_stats\"", saved);
            StringAssert.Contains("\"$endpoint\":\"" + new Uri(url).Authority + "/users/*\"", saved);
            StringAssert.Contains("\"$method\":\"GET\"", saved);
            StringAssert.Contains("\"$buckets\":[0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0]", saved);
            StringAssert.Contains("\"$failed\":1", saved);
            StringAssert.DoesNotContain("token", saved);
        }

        [UnityTest]
        public IEnumerator RefusedConnectionCountsAsFailure()
        {
            Start();
            server.Stop();
            using var request = UnityWebRequest.Get(url);
            var operation = DuckpanelUnity.Send(request);
            bool completed = false;
            operation.completed += _ => completed = true;
            now += 20;
            yield return Until(() => completed);
            Assert.AreEqual(UnityWebRequest.Result.ConnectionError, request.result);
            StringAssert.Contains("\"$failed\":1", Flush());
        }

        [UnityTest]
        public IEnumerator Disabled()
        {
            Start(network: false);
            yield return Get("/users");
            StringAssert.DoesNotContain("$network_stats", Flush());
        }

        [UnityTest]
        public IEnumerator OptedOut()
        {
            Start(optedOut: true);
            yield return Get("/users");
            StringAssert.DoesNotContain("$network_stats", Flush());
        }

        [UnityTest]
        public IEnumerator OwnEndpoint()
        {
            Start();
            yield return Get("/ingest/v1/batch");
            StringAssert.DoesNotContain("$network_stats", Flush());
        }

        [UnityTest]
        public IEnumerator DisposedImmediately()
        {
            Start();
            var request = UnityWebRequest.Get(url);
            var operation = DuckpanelUnity.Send(request);
            request.Dispose();
            yield return Until(() => operation.isDone);
            StringAssert.DoesNotContain("$network_stats", Flush());
        }

        [UnityTest]
        public IEnumerator BeforeInitWarnsOnceAndStillSends()
        {
            LogAssert.Expect(LogType.Warning, "duckpanel: Send before Init, call not measured");
            yield return Get("/first");
            yield return Get("/second");
            LogAssert.NoUnexpectedReceived();
        }
    }
}
