using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
                void Logger(string line, bool warning)
                {
                    if (warning) Debug.LogWarning(line);
                    else Debug.Log(line);
                }
                var summary = report.summary;
                string app = summary.outputPath;
                if (summary.platform == BuildTarget.Android)
                    RunAndroid(app, summary.buildStartedAt.ToUniversalTime(), EditorUserBuildSettings.exportAsGoogleAndroidProject,
                        Environment.GetEnvironmentVariable, Logger, mapped: LineMapBuild.Mapped(report));
                else if (summary.platform == BuildTarget.StandaloneOSX)
                    Run(Path.GetDirectoryName(app), app, null, Environment.GetEnvironmentVariable, Logger,
                        summary.buildStartedAt.ToUniversalTime(), mapped: LineMapBuild.Mapped(report));
            }
            catch (Exception)
            {
                Debug.LogWarning("duckpanel: symbol upload unavailable");
            }
        }

        internal static void RunAndroid(string output, DateTime startUtc, bool export, Func<string, string> env,
            Action<string, bool> logger, string unityVersion = null, string projectRoot = null, bool mapped = false) =>
            Run(null, output, null, env, logger, startUtc, export, unityVersion, projectRoot, mapped);

        internal static void Run(string folder, string app, string engine, Func<string, string> env,
            Action<string, bool> logger, DateTime startUtc, bool export = false, string unityVersion = null,
            string projectRoot = null, bool mapped = false)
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

                bool Upload(string filename, string label, string hash, Stream file, Func<Stream> reopen,
                    string debugId = null)
                {
                    string checkQuery = "symbols/check?fingerprint=" + hash;
                    if (debugId != null) checkQuery += "&debug_id=" + debugId;
                    using var check = Send(client, checkQuery, null);
                    if (check.StatusCode == HttpStatusCode.OK)
                    {
                        using var json = check.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                        var result = (Result)new DataContractJsonSerializer(typeof(Result)).ReadObject(json);
                        string state = result.state;
                        if (string.IsNullOrEmpty(state)) throw new InvalidDataException();
                        Log(label + " already there (" + state + ")", state == "failed" || state == "too_large");
                        return false;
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
                        return Stop(check);
                    }

                    string name = Uri.EscapeDataString(filename);
                    string query = $"symbols?name={name}&fingerprint={hash}";
                    if (debugId != null) query += "&debug_id=" + debugId;
                    using var put = Send(client, query, file, reopen);
                    if (put.StatusCode == HttpStatusCode.OK || put.StatusCode == HttpStatusCode.Accepted)
                        Log("uploaded " + label);
                    else return Stop(put);
                    return false;
                }

                const string mapName = "LineNumberMappings.json";
                bool disabled = bool.TryParse(env("DUCKPANEL_UPLOAD_LINE_MAP"), out bool option) && !option;
                var mapIds = new HashSet<string>();

                string BeeMap(string target) => Path.Combine(projectRoot ?? Directory.GetCurrentDirectory(),
                    "Library/Bee/artifacts", target, "il2cppOutput/cpp/Symbols", mapName);

                bool Fresh(string path) => File.Exists(path) && File.GetLastWriteTimeUtc(path) >= startUtc;

                bool CurrentBackup(string path, string bee)
                {
                    if (Fresh(path)) return true;
                    // Unchanged builds can preserve the original timestamp when copying from Bee.
                    if (!File.Exists(path) || !File.Exists(bee)) return false;
                    using var backup = File.OpenRead(path);
                    using var current = File.OpenRead(bee);
                    if (backup.Length != current.Length) return false;
                    using var sha = SHA256.Create();
                    return sha.ComputeHash(backup).SequenceEqual(sha.ComputeHash(current));
                }

                void UploadMaps(string path)
                {
                    if (path == null)
                    {
                        if (LineMapArgument.Enabled(env, unityVersion ?? Application.unityVersion))
                            Log("no IL2CPP line map (LineNumberMappings.json) from this build; C# lines will be missing", true);
                        return;
                    }
                    using var file = File.OpenRead(path);
                    using var sha = SHA256.Create();
                    string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                    foreach (string id in mapIds)
                    {
                        string label = mapName + " (" + id + ")";
                        try
                        {
                            if (Upload(mapName, label, hash, file, null, id)) return;
                        }
                        catch (Exception e)
                        {
                            Log(label + " upload failed (" + e.GetType().Name + ")", true);
                        }
                    }
                }

                const string suffix = "_BackUpThisFolder_ButDontShipItWithYourGame";
                const string symbols = "il2cppOutput/Symbols";
                if (folder == null)
                {
                    if (export || Directory.Exists(app))
                    {
                        string map = Path.Combine(app, "unityLibrary/src/main/Il2CppOutputProject/Source", symbols, mapName);
                        Log("exported Gradle project; use the Duckpanel CLI to upload Android symbols" +
                            (!disabled && mapped && File.Exists(map) ? " and " + map : ""));
                        return;
                    }
                    var backend = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Android);
                    string runtime = backend == ScriptingImplementation.IL2CPP ? "IL2CPP" : "Mono";
                    string preferred = $"{PlayerSettings.productName}-{PlayerSettings.bundleVersion}" +
                        $"-v{PlayerSettings.Android.bundleVersionCode}-{runtime}.symbols.zip";
                    var packageId = new Lazy<string>(() => Il2CppId(app, true));
                    var zip = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(app)))
                        .EnumerateFiles("*.symbols.zip")
                        .OrderByDescending(f => f.Name == preferred)
                        .ThenByDescending(f => f.LastWriteTimeUtc)
                        .FirstOrDefault(f => f.LastWriteTimeUtc >= startUtc ||
                            packageId.Value != null && packageId.Value == Il2CppId(f.FullName, false));
                    if (zip == null)
                    {
                        Log("no symbols.zip; set Build Profiles/Build Settings → Android → Debug Symbols " +
                            "to Public or Full with format Zip", true);
                        return;
                    }
                    using var archive = ZipFile.OpenRead(zip.FullName);
                    var selected = new Dictionary<string, (ZipArchiveEntry entry, bool full, string hash)>();
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Length < 52) continue;
                        if (entry.Length > 2L * 1024 * 1024 * 1024)
                        {
                            Log(entry.Name + " exceeds 2 GiB, skipped", true);
                            continue;
                        }
                        try
                        {
                            var symbol = Inspect(entry);
                            if (symbol.id == null) continue;
                            if (!selected.TryGetValue(symbol.id, out var old) || symbol.full && !old.full)
                                selected[symbol.id] = (entry, symbol.full, symbol.hash);
                        }
                        catch (Exception e)
                        {
                            Log(entry.Name + " inspection failed (" + e.GetType().Name + ")", true);
                        }
                    }
                    foreach (var pair in selected)
                    {
                        var entry = pair.Value.entry;
                        string name = entry.Name;
                        if (name.EndsWith(".dbg", StringComparison.Ordinal) || name.EndsWith(".sym", StringComparison.Ordinal))
                            name = Path.GetFileNameWithoutExtension(name);
                        if (name == "libil2cpp.so") mapIds.Add(pair.Key);
                        string label = name + " (" + pair.Key + ")";
                        try
                        {
                            if (Upload(name, label, pair.Value.hash, null, entry.Open)) return;
                        }
                        catch (Exception e)
                        {
                            Log(label + " upload failed (" + e.GetType().Name + ")", true);
                        }
                    }
                    if (!disabled && mapIds.Count != 0)
                    {
                        if (!mapped) { UploadMaps(null); return; }
                        string backup = Path.Combine(zip.DirectoryName, Path.GetFileNameWithoutExtension(app) + suffix, symbols, mapName);
                        string bee = BeeMap("Android");
                        UploadMaps(CurrentBackup(backup, bee) ? backup : Fresh(bee) ? bee : null);
                    }
                    return;
                }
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
                        if (Upload(Path.GetFileName(path), label, hash, file, null)) return;
                    }
                    catch (Exception e)
                    {
                        Log(label + " upload failed (" + e.GetType().Name + ")", true);
                    }
                }
                if (!disabled)
                {
                    // The recursive dSYM scan can include symbols from unrelated builds.
                    string library = Path.Combine(app, "Contents/Frameworks/GameAssembly.dylib");
                    var ids = new HashSet<Guid>();
                    if (!File.Exists(library) || !MachO(library, ids) || ids.Count == 0) return;
                    foreach (var id in ids) mapIds.Add(id.ToString());

                    if (!mapped) { UploadMaps(null); return; }
                    string bee = BeeMap("MacStandalonePlayerBuildProgram");
                    string preferred = Path.GetFileNameWithoutExtension(app) + suffix;
                    string map = Directory.EnumerateDirectories(folder, "*" + suffix)
                        .OrderByDescending(dir => Path.GetFileName(dir) == preferred)
                        .Select(dir => Path.Combine(dir, symbols, mapName))
                        .FirstOrDefault(path => CurrentBackup(path, bee));
                    UploadMaps(map);
                }
            }
            catch (Exception e)
            {
                Log("symbol upload unavailable (" + e.GetType().Name + ")", true);
            }
        }

        private static string Il2CppId(string path, bool package)
        {
            try
            {
                using var archive = ZipFile.OpenRead(path);
                const string library = "arm64-v8a/libil2cpp.so";
                string prefix = path.EndsWith(".aab", StringComparison.OrdinalIgnoreCase) ? "base/lib/" : "lib/";
                var entry = package ? archive.GetEntry(prefix + library) :
                    archive.GetEntry(library + ".dbg") ?? archive.GetEntry(library + ".sym") ?? archive.GetEntry(library);
                return entry == null || entry.Length > 2L * 1024 * 1024 * 1024
                    ? null : Inspect(entry, requireSymbols: false).id;
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Zip entries cannot seek. Spool one at a time while hashing so section headers
        // at the end can reference earlier notes and names. Reopen only winners for PUT.
        private static (string id, bool full, string hash) Inspect(ZipArchiveEntry entry, bool requireSymbols = true)
        {
            using var temp = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192, FileOptions.DeleteOnClose);
            using var sha = SHA256.Create();
            using (var input = entry.Open())
            using (var hashing = new CryptoStream(temp, sha, CryptoStreamMode.Write, true))
                input.CopyTo(hashing);
            temp.Position = 0;
            using var reader = new BinaryReader(temp);
            if (temp.Length < 52 || reader.ReadUInt32() != 0x464c457f) return default;
            int format = reader.ReadByte();
            if ((format != 1 && format != 2) || reader.ReadByte() != 1) return default;
            bool wide = format == 2;
            long Field() => wide ? reader.ReadInt64() : reader.ReadUInt32();
            temp.Position = wide ? 40 : 32;
            long table = Field();
            temp.Position = wide ? 58 : 46;
            int stride = reader.ReadUInt16(), count = reader.ReadUInt16(), names = reader.ReadUInt16();
            if (stride < (wide ? 64 : 40) || names >= count || table < 0 ||
                table > temp.Length - (long)stride * count) return default;

            (uint name, uint type, long offset, long size) Section(int index)
            {
                temp.Position = table + (long)index * stride;
                uint name = reader.ReadUInt32(), type = reader.ReadUInt32();
                temp.Position += wide ? 16 : 8;
                return (name, type, Field(), Field());
            }

            var strings = Section(names);
            bool Valid(long offset, long size) => offset >= 0 && size > 0 && offset <= temp.Length - size;
            if (!Valid(strings.offset, strings.size)) return default;
            string id = null;
            bool full = false, symbols = false;
            for (int i = 1; i < count; i++)
            {
                var section = Section(i);
                if (section.type == 8 || !Valid(section.offset, section.size)) continue; // SHT_NOBITS
                if (section.name < strings.size)
                {
                    temp.Position = strings.offset + section.name;
                    string name = System.Text.Encoding.ASCII.GetString(
                        reader.ReadBytes((int)Math.Min(12, strings.size - section.name)));
                    full |= name.StartsWith(".debug_info\0", StringComparison.Ordinal);
                    symbols |= name.StartsWith(".symtab\0", StringComparison.Ordinal);
                }
                if (section.type != 7) continue; // SHT_NOTE
                long end = section.offset + section.size;
                temp.Position = section.offset;
                while (temp.Position <= end - 12)
                {
                    long owner = reader.ReadUInt32(), length = reader.ReadUInt32();
                    uint type = reader.ReadUInt32();
                    long descriptor = temp.Position + ((owner + 3) & ~3L);
                    if (descriptor + length > end) break;
                    if (owner == 4 && type == 3 && length > 0 && length <= 1024 &&
                        reader.ReadUInt32() == 0x00554e47) // GNU, NT_GNU_BUILD_ID
                        id = Hex(reader.ReadBytes((int)length));
                    temp.Position = descriptor + ((length + 3) & ~3L);
                }
            }
            return id != null && (!requireSymbols || full || symbols) ? (id, full, Hex(sha.Hash)) : default;
        }

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static string PlaybackEngine() =>
            BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.StandaloneOSX, BuildOptions.None);

        [DataContract]
        private sealed class Result
        {
            [DataMember] public string state = null;
        }

        private static HttpResponseMessage Send(HttpClient client, string route, Stream file, Func<Stream> reopen = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var opened = reopen?.Invoke();
                var source = opened ?? file;
                using var request = new HttpRequestMessage(source == null ? HttpMethod.Get : HttpMethod.Put, route);
                if (source != null)
                {
                    if (opened == null) file.Position = 0;
                    request.Content = new CompressedFile(source);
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
                        // Native reports format LC_UUID bytes in file order.
                        ids.Add(Guid.ParseExact(BitConverter.ToString(reader.ReadBytes(16)).Replace("-", ""), "N"));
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
