using System;
using System.Collections;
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

        private static async Task<Fields[]> Receive(HttpListener server)
        {
            var context = await server.GetContextAsync().ConfigureAwait(false);
            using var gzip = new GZipStream(context.Request.InputStream, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            var batch = (Fields)Json.Read(reader.ReadToEnd());
            context.Response.StatusCode = 204;
            context.Response.Close();
            return ((List<object>)batch["events"]).Cast<Fields>().ToArray();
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
            var first = Receive(server);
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
            for (int i = 0; i < 30; i++)
            {
                now += 16;
                yield return null;
            }
            client.SaveAndFlush();
            yield return new WaitUntil(() => first.IsCompleted);
            var stats = first.Result.Single(item => (string)item["event"] == "$frame_stats");
            var buckets = (List<object>)Props(stats)["$buckets"];
            Assert.GreaterOrEqual(buckets.Sum(value => Convert.ToInt32(value)), 20);

            var second = Receive(server);
            var previous = SceneManager.GetActiveScene();
            var level = SceneManager.CreateScene("Level2");
            Assert.IsTrue(SceneManager.SetActiveScene(level));
            now += 16;
            yield return null;
            host.enabled = false;
            client.SaveAndFlush();
            yield return new WaitUntil(() => second.IsCompleted);
            var load = second.Result.Single(item => (string)item["event"] == "$screen_load");
            Assert.AreEqual("Level2", Props(load)["$screen_name"]);
            Assert.AreEqual(1, first.Result.Concat(second.Result).Count(item =>
                (string)item["event"] == "$app_start" && (string)Props(item)["$start_kind"] == "cold"));

            var close = client.DisposeAsync().AsTask();
            yield return new WaitUntil(() => close.IsCompleted);
            close.GetAwaiter().GetResult();
            UnityEngine.Object.Destroy(host.gameObject);
            SceneManager.SetActiveScene(previous);
            yield return SceneManager.UnloadSceneAsync(level);
        }
    }
}
