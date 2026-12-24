using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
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

        private readonly ConcurrentQueue<(string Type, byte[] Body)> uploads = new();

        private async Task Receive(HttpListener server, ConcurrentQueue<Fields> events)
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) when (!server.IsListening) { return; }
                if (context.Request.HttpMethod == "PUT")
                {
                    using var body = new MemoryStream();
                    context.Request.InputStream.CopyTo(body);
                    uploads.Enqueue((context.Request.ContentType, body.ToArray()));
                    context.Response.StatusCode = 204;
                    context.Response.Close();
                    continue;
                }
                using var gzip = new GZipStream(context.Request.InputStream, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);
                var batch = (Fields)Json.Read(reader.ReadToEnd());
                string id = null;
                foreach (Fields item in (List<object>)batch["events"])
                {
                    events.Enqueue(item);
                    if (Props(item).TryGetValue("$attachments", out var entries))
                        id = (string)((Fields)((List<object>)entries).Single())["id"];
                }
                if (id != null)
                {
                    var answer = System.Text.Encoding.UTF8.GetBytes(Json.Write(new Fields
                    {
                        ["attachments"] = new[] { new Fields { ["id"] = id, ["token"] = "test" } }
                    }));
                    context.Response.ContentLength64 = answer.Length;
                    context.Response.OutputStream.Write(answer, 0, answer.Length);
                    context.Response.Close();
                    continue;
                }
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
            var canCapture = Screenshots.CanCapture;
            Screenshots.CanCapture = () => true;
            var client = DuckpanelUnity.Init("play-tests", new DuckpanelOptions
            {
                Endpoint = endpoint,
                AttachScreenshot = true,
                NoScreenshotOn = new[] { "Level2" },
                FlushAt = 1,
                MonotonicClock = () => now,
                UtcNow = () => DateTimeOffset.UnixEpoch,
                FlushInterval = TimeSpan.FromMinutes(10)
            });
            Screenshots.CanCapture = canCapture;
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

            host.enabled = true;
            var grab = Screenshots.Grab;
            var size = Screenshots.ScreenSize;
            int calls = 0;
            IEnumerator Report(string name, bool capture, bool screenshot = false)
            {
                now += 2100;
                ((DuckpanelBehaviour)host).LogHandler(name + ": test", "", LogType.Exception);
                Fields ReportProps() => events.Where(e => (string)e["event"] == "$error")
                    .Select(Props).SingleOrDefault(p => (string)p["$error_type"] == name);
                float deadline = Time.realtimeSinceStartup + 3;
                if (capture)
                {
                    // The batch-mode editor never reaches end of frame. The windowed player
                    // check covers the coroutine, so drive its capture step directly here.
                    yield return new WaitUntil(() => Screenshots.Pending || Time.realtimeSinceStartup > deadline);
                    Assert.IsTrue(Screenshots.Pending, name);
                    // The batch-mode editor has no Game View.
                    if (name == "Headless")
                        LogAssert.Expect(LogType.Error, new Regex("CaptureScreenshotAsTexture"));
                    Screenshots.Capture(client);
                }
                yield return new WaitUntil(() => Screenshots.Pending || ReportProps() != null ||
                    Time.realtimeSinceStartup > deadline);
                Assert.IsFalse(Screenshots.Pending, name);
                var props = ReportProps();
                Assert.IsNotNull(props, name);
                Assert.AreEqual(screenshot, props.ContainsKey("$attachments"), name);
                if (screenshot)
                    Assert.AreEqual("screenshot", ((Fields)((List<object>)props["$attachments"]).Single())["kind"]);
            }
            try
            {
                Screenshots.Grab = () => { calls++; return grab(); };
                yield return Report("ExcludedScene", capture: false);
                SceneManager.SetActiveScene(previous);
                client.Screen("Game");
                var marker = host.gameObject.AddComponent<DuckpanelNoScreenshot>();
                yield return Report("Blocked", capture: false);
                marker.enabled = false;
                Assert.AreEqual(0, calls);
                yield return Report("Headless", capture: true);
                Assert.AreEqual(1, calls);
                Screenshots.Grab = () =>
                {
                    calls++;
                    var texture = new Texture2D(64, 48, TextureFormat.RGBA32, false);
                    texture.SetPixels(Enumerable.Repeat(Color.red, 64 * 48).ToArray());
                    texture.Apply();
                    return texture;
                };
                Screenshots.ScreenSize = () => new Vector2Int(65, 48);
                yield return Report("WrongSize", capture: true);
                Assert.AreEqual(2, calls);
                Screenshots.ScreenSize = () => new Vector2Int(64, 48);
                yield return Report("Captured", capture: true, screenshot: true);
                yield return new WaitUntil(() => !uploads.IsEmpty);
                var upload = uploads.Single();
                Assert.AreEqual("image/jpeg", upload.Type);
                CollectionAssert.AreEqual(new byte[] { 255, 216 }, upload.Body.Take(2));
            }
            finally
            {
                Screenshots.Grab = grab;
                Screenshots.ScreenSize = size;
            }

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
