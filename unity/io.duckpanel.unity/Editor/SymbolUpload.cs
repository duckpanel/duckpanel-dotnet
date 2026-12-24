using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

[assembly: InternalsVisibleTo("Duckpanel.Unity.Tests")]

namespace Duckpanel.Unity.Editor
{
    internal sealed class SymbolUpload : IPostprocessBuildWithReport
    {
        public int callbackOrder => 1000;

        public void OnPostprocessBuild(BuildReport report)
        {
            try
            {
                if (report.summary.platform != BuildTarget.StandaloneOSX) return;
                string app = report.summary.outputPath;
                Run(Path.GetDirectoryName(app), app, null, Environment.GetEnvironmentVariable,
                    (line, warning) =>
                    {
                        if (warning) Debug.LogWarning(line);
                        else Debug.Log(line);
                    });
            }
            catch (Exception)
            {
                Debug.LogWarning("duckpanel: symbol upload unavailable");
            }
        }

        internal static void Run(string folder, string app, string engine, Func<string, string> env,
            Action<string, bool> logger)
        {
            string token = null;
            void Log(string message, bool warning = false)
            {
                if (!string.IsNullOrEmpty(token)) message = message.Replace(token, "[redacted]");
                logger("duckpanel: " + message, warning);
            }

            try
            {
                if (string.Equals(env("DUCKPANEL_UPLOAD_SYMBOLS"), "false", StringComparison.OrdinalIgnoreCase))
                    return;
                token = env("DUCKPANEL_UPLOAD_TOKEN");
                if (string.IsNullOrWhiteSpace(token))
                {
                    Log("no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded");
                    return;
                }

                string url = env("DUCKPANEL_URL");
                if (string.IsNullOrWhiteSpace(url)) url = "https://ingest.duckpanel.io";
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                {
                    BaseAddress = new Uri(url.TrimEnd('/') + "/v1/symbols"),
                    Timeout = TimeSpan.FromMinutes(30)
                };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                engine ??= PlaybackEngine();
                foreach (string path in Files(folder, app, engine))
                {
                    string label = Path.GetFileName(path);
                    try
                    {
                        long size = new FileInfo(path).Length;
                        label += $" ({size / 1000000.0:0.###} MB)";
                        if (size > 2L * 1024 * 1024 * 1024)
                        {
                            Log(label + " exceeds 2 GiB, skipped", true);
                            continue;
                        }

                        if (!MachO(path, null)) continue;
                        using var file = File.OpenRead(path);
                        using var sha = SHA256.Create();
                        string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                        using var check = Send(client, "symbols/check?fingerprint=" + hash, null);
                        if (check.StatusCode == HttpStatusCode.OK)
                        {
                            using var json = check.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                            var result = (Result)new DataContractJsonSerializer(typeof(Result)).ReadObject(json);
                            string state = result.state;
                            if (string.IsNullOrEmpty(state)) throw new InvalidDataException();
                            Log(label + " already there (" + state + ")", state == "failed" || state == "too_large");
                            continue;
                        }

                        bool Stop(HttpResponseMessage response)
                        {
                            int status = (int)response.StatusCode;
                            string reason = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            reason = reason.Replace(token, "[redacted]");
                            if (reason.Length > 200) reason = reason.Substring(0, 200);
                            Log($"{label} HTTP {status} {reason}", true);
                            return status == 401 || status == 409 || status == 503;
                        }

                        if (check.StatusCode != HttpStatusCode.NotFound)
                        {
                            if (Stop(check)) return;
                            continue;
                        }

                        string name = Uri.EscapeDataString(Path.GetFileName(path));
                        using var put = Send(client, $"symbols?name={name}&fingerprint={hash}", file);
                        if (put.StatusCode == HttpStatusCode.OK || put.StatusCode == HttpStatusCode.Accepted)
                            Log("uploaded " + label);
                        else if (Stop(put)) return;
                    }
                    catch (Exception e)
                    {
                        Log(label + " upload failed (" + e.GetType().Name + ")", true);
                    }
                }
            }
            catch (Exception e)
            {
                Log("symbol upload unavailable (" + e.GetType().Name + ")", true);
            }
        }

        private static string PlaybackEngine() =>
            BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.StandaloneOSX, BuildOptions.None);

        [DataContract]
        private sealed class Result
        {
            [DataMember] public string state = null;
        }

        private static HttpResponseMessage Send(HttpClient client, string route, Stream file)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(file == null ? HttpMethod.Get : HttpMethod.Put, route);
                if (file != null)
                {
                    file.Position = 0;
                    request.Content = new CompressedFile(file);
                }
                var response = client.SendAsync(request).GetAwaiter().GetResult();
                if ((int)response.StatusCode != 429 || attempt != 0) return response;
                using (response)
                {
                    var retry = response.Headers.RetryAfter;
                    var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
                    Thread.Sleep(TimeSpan.FromSeconds(Math.Min(60, Math.Max(0, wait.TotalSeconds))));
                }
            }
        }

        private sealed class CompressedFile : HttpContent
        {
            private readonly Stream file;

            internal CompressedFile(Stream file)
            {
                this.file = file;
                Headers.ContentEncoding.Add("gzip");
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                using var gzip = new GZipStream(stream, CompressionMode.Compress, true);
                await file.CopyToAsync(gzip).ConfigureAwait(false);
            }
        }

        private static IEnumerable<string> Files(string folder, string app, string engine)
        {
            // The recursive scan includes a backup beside the .app. Also check beside the output folder.
            string backup = Path.Combine(Path.GetDirectoryName(folder), Path.GetFileNameWithoutExtension(app)
                + "_BackUpThisFolder_ButDontShipItWithYourGame");
            foreach (string directory in new[] { folder, backup })
            {
                if (!Directory.Exists(directory)) continue;
                foreach (string bundle in Directory.EnumerateDirectories(directory, "*.dSYM", SearchOption.AllDirectories))
                {
                    foreach (string file in Dwarf(bundle))
                        yield return file;
                }
            }

            string variations = Path.Combine(engine, "Variations");
            if (!Directory.Exists(variations)) yield break;
            var ids = new HashSet<Guid>();
            foreach (string binary in Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories))
                MachO(binary, ids);
            var smallest = new Dictionary<Guid, FileInfo>();
            foreach (string variation in Directory.EnumerateDirectories(variations))
            {
                foreach (string file in Dwarf(Path.Combine(variation, "UnityPlayer.dSYM")))
                {
                    var candidate = new HashSet<Guid>();
                    MachO(file, candidate);
                    var info = new FileInfo(file);
                    foreach (Guid id in candidate)
                    {
                        if (!ids.Contains(id)) continue;
                        if (!smallest.TryGetValue(id, out var current) || info.Length < current.Length)
                            smallest[id] = info;
                    }
                }
            }
            // A universal file can win for multiple UUIDs.
            var selected = new HashSet<string>();
            foreach (var info in smallest.Values)
                if (selected.Add(info.FullName)) yield return info.FullName;
        }

        private static IEnumerable<string> Dwarf(string bundle)
        {
            string path = Path.Combine(bundle, "Contents", "Resources", "DWARF");
            return Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                : Array.Empty<string>();
        }

        // BinaryReader is little-endian. Fat headers usually use network byte order.
        private static bool MachO(string path, HashSet<Guid> ids)
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            uint Word(bool swap)
            {
                uint value = reader.ReadUInt32();
                return swap ? (uint)IPAddress.NetworkToHostOrder((int)value) : value;
            }

            bool Slice(long start, long length)
            {
                if (length < 28 || start < 0 || start > stream.Length - length) return false;
                stream.Position = start;
                uint magic = Word(false);
                bool swap = magic == 0xcefaedfe || magic == 0xcffaedfe;
                if (!swap && magic != 0xfeedface && magic != 0xfeedfacf) return false;
                int header = magic == 0xfeedfacf || magic == 0xcffaedfe ? 32 : 28;
                stream.Position = start + 16;
                uint count = Word(swap);
                long end = start + header + Word(swap);
                if (end > start + length) return false;
                if (ids == null) return true;
                stream.Position = start + header;
                for (uint i = 0; i < count && stream.Position <= end - 8; i++)
                {
                    long pos = stream.Position;
                    uint command = Word(swap);
                    uint size = Word(swap);
                    if (size < 8 || size > end - pos) break;
                    if (command == 0x1b && size >= 24) // LC_UUID
                    {
                        ids.Add(new Guid(reader.ReadBytes(16)));
                        break;
                    }
                    stream.Position = pos + size;
                }
                return true;
            }

            if (stream.Length < 4) return false;
            uint fat = Word(false);
            bool reversed = fat == 0xbebafeca || fat == 0xbfbafeca;
            if (!reversed && fat != 0xcafebabe && fat != 0xcafebabf) return Slice(0, stream.Length);
            if (stream.Length < 8) return false;
            bool wide = fat == 0xbfbafeca || fat == 0xcafebabf;
            int stride = wide ? 32 : 20;
            uint slices = Word(reversed);
            if (slices > (stream.Length - 8) / stride) return false;
            long Field()
            {
                if (!wide) return Word(reversed);
                long value = reader.ReadInt64();
                return reversed ? IPAddress.NetworkToHostOrder(value) : value;
            }
            bool found = false;
            for (int i = 0; i < slices; i++)
            {
                stream.Position = 16 + (long)i * stride;
                found |= Slice(Field(), Field());
            }
            return found;
        }
    }
}
