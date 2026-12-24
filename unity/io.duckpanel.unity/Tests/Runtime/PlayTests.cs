using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Fields = System.Collections.Generic.Dictionary<string, object>;

namespace Duckpanel.Unity.PlayTests
{
    public class PlayTests
    {
        private static MonoBehaviour Host() => Resources.FindObjectsOfTypeAll<MonoBehaviour>()
            .Single(component => component.GetType().FullName == "Duckpanel.Unity.DuckpanelBehaviour");

        private static async Task Receive(HttpListener server, ConcurrentQueue<Fields> events)
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) when (!server.IsListening) { return; }
                using var gzip = new GZipStream(context.Request.InputStream, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);
                var batch = (Fields)Json.Read(reader.ReadToEnd());
                foreach (Fields item in (List<object>)batch["events"]) events.Enqueue(item);
                context.Response.StatusCode = 204;
                context.Response.Close();
            }
        }

        private static IEnumerator Deliver(DuckpanelClient client, Task receiver)
        {
            client.SaveAndFlush();
            var flush = client.FlushAsync();
            yield return new WaitUntil(() => flush.IsCompleted || receiver.IsCompleted);
            if (receiver.IsCompleted) receiver.GetAwaiter().GetResult();
            flush.GetAwaiter().GetResult();
        }

        private static Fields Props(Fields item) => (Fields)item["props"];

        [UnityTest, Timeout(60000)]
        public IEnumerator EarlyHostMeasuresFramesColdStartAndSceneChange()
        {
            var host = Host();
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var endpoint = "http://" + probe.LocalEndpoint;
            probe.Stop();
            using var server = new HttpListener();
            server.Prefixes.Add(endpoint + "/");
            server.Start();

            int now = 0;
            var events = new ConcurrentQueue<Fields>();
            var receiver = Receive(server, events);
            var client = DuckpanelUnity.Init("play-tests", new DuckpanelOptions
            {
                Endpoint = endpoint,
                MonotonicClock = () => now,
                UtcNow = () => DateTimeOffset.UnixEpoch,
                FlushInterval = TimeSpan.FromMinutes(10)
            });
            Assert.IsNotNull(client);
            Assert.AreSame(host, Host());
            yield return new WaitUntil(() => client.Measures(PerformanceKind.Frames));
            // A headless editor can start without game view focus.
            host.SendMessage("OnApplicationFocus", true);
            int start = Time.frameCount;
            for (int i = 0; i < 30; i++)
            {
                now += 16;
                yield return null;
            }
            Assert.GreaterOrEqual(Time.frameCount - start, 30);
            yield return Deliver(client, receiver);
            var first = events.ToArray();
            var totals = first.Where(item => (string)item["event"] == "$frame_stats")
                .Select(item => ((List<object>)Props(item)["$buckets"]).Sum(value => Convert.ToInt32(value)));
            Assert.GreaterOrEqual(totals.DefaultIfEmpty(0).Max(), 20,
                "Received events: " + string.Join(", ", first.Select(item => item["event"])));

            var previous = SceneManager.GetActiveScene();
            var level = SceneManager.CreateScene("Level2");
            Assert.IsTrue(SceneManager.SetActiveScene(level));
            now += 16;
            yield return null;
            host.enabled = false;
            yield return Deliver(client, receiver);
            var load = events.Skip(first.Length).Single(item => (string)item["event"] == "$screen_load");
            Assert.AreEqual("Level2", Props(load)["$screen_name"]);
            Assert.AreEqual(1, events.Count(item =>
                (string)item["event"] == "$app_start" && (string)Props(item)["$start_kind"] == "cold"));

            var close = client.DisposeAsync().AsTask();
            yield return new WaitUntil(() => close.IsCompleted);
            close.GetAwaiter().GetResult();
            server.Stop();
            yield return new WaitUntil(() => receiver.IsCompleted);
            receiver.GetAwaiter().GetResult();
            UnityEngine.Object.Destroy(host.gameObject);
            SceneManager.SetActiveScene(previous);
            yield return SceneManager.UnloadSceneAsync(level);
        }
    }
}
