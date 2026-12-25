#if UNITY_EDITOR_OSX || !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Duckpanel.Unity.Editor;
using NUnit.Framework;

namespace Duckpanel.Unity.Tests
{
    public class SymbolUploadTests
    {
        private const string Token = "fixture-secret";
        private string root, build, app, dwarf, url, state, name, fingerprint;
        private HttpListener server;
        private Thread thread;
        private readonly List<string> requests = new List<string>();
        private string mapOption, existingMap;
        private bool stopMap, stopMapCheck;
        private int calls, puts, reject;
        private byte[] body;
        private readonly List<string> logs = new List<string>();
        private readonly List<string> warnings = new List<string>();
        private readonly Queue<DateTime> window = new Queue<DateTime>();
        private Exception failure;
        private volatile bool closing;

        [SetUp]
        public void SetUp()
        {
            requests.Clear();
            existingMap = null;
            mapOption = "false";
            stopMap = stopMapCheck = false;
            logs.Clear();
            warnings.Clear();
            window.Clear();
            failure = null;
            closing = false;
            calls = puts = reject = 0;
            state = fingerprint = null;
            root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            build = Path.Combine(root, "output");
            app = Path.Combine(build, "Game.app");
            Directory.CreateDirectory(app);
            dwarf = MakeSymbols("Game", build);
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            url = "http://127.0.0.1:" + ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            server = new HttpListener();
            server.Prefixes.Add(url + "/");
            server.Start();
            thread = new Thread(Serve) { IsBackground = true };
            thread.Start();
        }

        private string MakeSymbols(string file, string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(root, file + ".c"), "int main(void) { return 0; }");
            string arch = file == "UnityPlayer" || file == "GameAssembly" || file == "UnityFramework"
                ? "-arch arm64 -arch x86_64" : "";
            foreach (string args in new[]
            {
                $"clang -g {arch} -c {file}.c -o {file}.o",
                $"clang {arch} {file}.o -o {file}",
                $"dsymutil {file}"
            })
            {
                using var process = Process.Start(new ProcessStartInfo("xcrun", args)
                    { WorkingDirectory = root, UseShellExecute = false });
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode);
            }
            Directory.Move(Path.Combine(root, file + ".dSYM"), Path.Combine(folder, file + ".dSYM"));
            return Path.Combine(folder, file + ".dSYM/Contents/Resources/DWARF", file);
        }

        [TearDown]
        public void TearDown()
        {
            closing = true;
            server?.Close();
            thread?.Join();
            Directory.Delete(root, true);
            Assert.IsNull(failure);
            foreach (string line in logs)
            {
                StringAssert.StartsWith("duckpanel: ", line);
                StringAssert.DoesNotContain(Token, line);
            }
        }

        private void Serve()
        {
            while (server.IsListening)
            {
                try
                {
                    var context = server.GetContext();
                    using var response = context.Response;
                    var result = Handle(context.Request, response);
                    response.StatusCode = result.code;
                    byte[] bytes = Encoding.UTF8.GetBytes(result.text);
                    response.ContentLength64 = bytes.Length;
                    response.OutputStream.Write(bytes, 0, bytes.Length);
                }
                catch (Exception e)
                {
                    if (!closing) failure = e;
                    return;
                }
            }
        }

        private (int code, string text) Handle(HttpListenerRequest request, HttpListenerResponse response)
        {
            requests.Add(request.RawUrl);
            calls++;
            if (request.Headers["Authorization"] != "Bearer " + Token || reject == 401)
                return (401, "bad token " + Token + new string('x', 250));
            while (window.Count > 0 && window.Peek() < DateTime.UtcNow.AddMinutes(-1)) window.Dequeue();
            if (window.Count >= 30)
            {
                response.Headers["Retry-After"] = "1";
                return (429, "slow down");
            }
            window.Enqueue(DateTime.UtcNow);
            string hash = request.QueryString["fingerprint"];
            if (request.HttpMethod == "GET" && request.Url.AbsolutePath == "/v1/symbols/check")
            {
                string id = request.QueryString["debug_id"];
                if (stopMapCheck && id != null) return (503, "unavailable " + Token);
                string key = id == null ? hash : hash + "-" + CanonicalId(id);
                return key == existingMap || key == fingerprint || state != null
                    ? (200, "{\"state\":\"" + (state ?? "ready") + "\"}") : (404, "");
            }
            if (request.HttpMethod != "PUT" || request.Url.AbsolutePath != "/v1/symbols")
                return (400, "wrong route");
            puts++;
            if (reject == 503) return (503, "symbol conversion is not set up on this server");
            if (reject == 409) return (409, "{\"reason\":\"billing limit\"}");
            name = request.QueryString["name"];
            if (request.Headers["Content-Encoding"] != "gzip") return (400, "expected gzip");
            using var zip = new GZipStream(request.InputStream, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            zip.CopyTo(buffer);
            body = buffer.ToArray();
            using var sha = SHA256.Create();
            if (hash != string.Concat(sha.ComputeHash(body).Select(b => b.ToString("x2"))))
                return (400, "wrong hash");
            if (request.QueryString["debug_id"] != null)
                return stopMap ? (503, "unavailable") : (202, "");
            if (hash == fingerprint) return (200, "");
            fingerprint = hash;
            return (202, "");
        }

        private void Upload(string token = Token, string enabled = null, bool mapped = true)
        {
            SymbolUpload.Run(build, app, root, key => key switch
            {
                "DUCKPANEL_UPLOAD_TOKEN" => token,
                "DUCKPANEL_URL" => url,
                "DUCKPANEL_UPLOAD_SYMBOLS" => enabled,
                "DUCKPANEL_UPLOAD_LINE_MAP" => mapOption,
                _ => null
            }, (line, warning) =>
            {
                logs.Add(line);
                if (warning) warnings.Add(line);
            }, startUtc: DateTime.UtcNow.AddMinutes(-1), unityVersion: "6000.0", projectRoot: root, mapped: mapped);
        }

        private void Android(bool export = false, string output = null, bool mapped = true)
        {
            SymbolUpload.RunAndroid(output ?? Path.Combine(build, "Game.aab"), DateTime.UtcNow.AddMinutes(-1),
                export, key => key == "DUCKPANEL_UPLOAD_LINE_MAP" ? mapOption :
                    key == "DUCKPANEL_UPLOAD_TOKEN" ? Token : key == "DUCKPANEL_URL" ? url : null,
                (line, warning) =>
                {
                    logs.Add(line);
                    if (warning) warnings.Add(line);
                }, unityVersion: "2022.3", projectRoot: root, mapped: mapped);
        }

        private const string Map = "LineNumberMappings.json";
        private const string Hash = "44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a";
        private string WriteMap(string relative = "Game_BackUpThisFolder_ButDontShipItWithYourGame/il2cppOutput/Symbols")
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(build, relative)).FullName, Map);
            File.WriteAllText(path, "{}");
            return path;
        }

        private string[] AssemblyIds()
        {
            string source = MakeSymbols("GameAssembly", build);
            File.Move(source, source + ".dylib");
            string frameworks = Directory.CreateDirectory(Path.Combine(app, "Contents/Frameworks")).FullName;
            File.Copy(Path.Combine(root, "GameAssembly"), Path.Combine(frameworks, "GameAssembly.dylib"));
            var ids = Uuids("GameAssembly");
            Assert.AreEqual(2, ids.Length);
            return ids;
        }

        private string[] Uuids(string binary)
        {
            using var process = Process.Start(new ProcessStartInfo("xcrun", "dwarfdump --uuid " + binary)
                { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true });
            var ids = process.StandardOutput.ReadToEnd().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ')[1].ToLowerInvariant()).ToArray();
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode);
            return ids;
        }

        private static Guid CanonicalId(string id)
        {
            if (id.Contains("-")) return Guid.Parse(id);
            string hex = id.PadRight(32, '0');
            var bytes = new byte[16];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return new Guid(bytes);
        }

        private static string Check(string id) => "/v1/symbols/check?fingerprint=" + Hash + "&debug_id=" + id;
        private static string Put(string id) => "/v1/symbols?name=" + Map + "&fingerprint=" + Hash + "&debug_id=" + id;

        [Test]
        public void OnlyBuiltAppIds()
        {
            mapOption = "true";
            var ids = AssemblyIds();
            string other = Uuids("Game").Single();
            CollectionAssert.DoesNotContain(ids, other);
            string dir = Path.Combine(build, "Other_BackUpThisFolder_ButDontShipItWithYourGame",
                "GameAssembly.dSYM/Contents/Resources/DWARF");
            File.Copy(dwarf, Path.Combine(Directory.CreateDirectory(dir).FullName, "GameAssembly.dylib"));
            WriteMap();
            Upload();
            Assert.IsFalse(requests.Any(r => r.Contains(other)));
            foreach (string id in ids) CollectionAssert.Contains(requests, Put(id));
        }

        [Test]
        public void MacWithoutMappingSkipsFreshFile()
        {
            mapOption = "true";
            AssemblyIds();
            WriteMap();
            Upload(mapped: false);
            Assert.AreEqual(4, calls);
            StringAssert.Contains("no IL2CPP line map", warnings.Single());
        }

        [Test]
        public void AndroidWithoutMappingSkipsFreshFile()
        {
            mapOption = null;
            WriteMap();
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
            {
                using var entry = archive.CreateEntry("1/libil2cpp.so.sym").Open();
                byte[] bytes = Elf(".symtab", 1);
                entry.Write(bytes, 0, bytes.Length);
            }
            Android(mapped: false);
            Assert.AreEqual(2, calls);
            Assert.IsEmpty(warnings);
        }

        [Test]
        public void MacMapDisabled()
        {
            mapOption = "false";
            AssemblyIds();
            WriteMap();
            Upload();
            Assert.AreEqual(4, calls);
            Assert.IsEmpty(warnings);
        }

        private void BeeMap(string target, string content, bool old)
        {
            string dir = Path.Combine(root, "Library/Bee/artifacts", target, "il2cppOutput/cpp/Symbols");
            string path = Path.Combine(Directory.CreateDirectory(dir).FullName, Map);
            File.WriteAllText(path, content);
            if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MacOldBackupMatchesBee(bool matches)
        {
            mapOption = "true";
            var ids = AssemblyIds();
            File.SetLastWriteTimeUtc(WriteMap(), DateTime.UtcNow.AddDays(-1));
            BeeMap("MacStandalonePlayerBuildProgram", matches ? "{}" : "[]", true);
            Upload();
            if (matches)
            {
                foreach (string id in ids) CollectionAssert.Contains(requests, Put(id));
                Assert.IsEmpty(warnings);
            }
            else
            {
                Assert.AreEqual(4, calls);
                StringAssert.Contains("no IL2CPP line map", warnings.Single());
            }
        }

        [Test]
        public void AndroidCachedSymbolsAndMap()
        {
            mapOption = "true";
            WriteMap();
            byte[] bytes = Elf(".debug_info", 1);
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
            using (var entry = archive.CreateEntry("arm64-v8a/libil2cpp.so.dbg").Open())
                entry.Write(bytes, 0, bytes.Length);
            using var sha = SHA256.Create();
            fingerprint = string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
            existingMap = Hash + "-b9ce0d01-26a7-6736-0000-000000000000";

            Android();

            Assert.AreEqual(0, puts, string.Join(", ", requests));
            CollectionAssert.AreEqual(new[] { "/v1/symbols/check?fingerprint=" + fingerprint, Check("010dceb9a7263667") }, requests);
            Assert.IsEmpty(warnings);
        }

        [TestCase("matching")]
        [TestCase("different")]
        [TestCase("missing")]
        [TestCase("fresh")]
        public void AndroidMapPerId(string backup)
        {
            mapOption = "true";
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
                foreach (string suffix in new[] { "", ".dbg" })
                {
                    using var entry = archive.CreateEntry("arm64-v8a/libil2cpp.so" + suffix).Open();
                    byte[] bytes = Elf(suffix == "" ? ".symtab" : ".debug_info", 1);
                    entry.Write(bytes, 0, bytes.Length);
                }
            if (backup != "missing")
            {
                string path = WriteMap();
                if (backup == "different") File.WriteAllText(path, "[]");
                if (backup != "fresh") File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            }
            BeeMap("Android", backup == "fresh" ? "[]" : "{}", backup == "matching");
            Android();
            const string id = "010dceb9a7263667";
            CollectionAssert.AreEqual(new[] { Check(id), Put(id) }, requests.Skip(2).ToArray());
            Assert.IsEmpty(warnings);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UniversalMap(bool cached)
        {
            mapOption = null;
            var ids = AssemblyIds();
            WriteMap();
            if (cached) existingMap = Hash + "-" + ids[0];
            Upload();
            Assert.AreEqual(4, requests.FindIndex(r => r.Contains(Hash)));
            foreach (string id in ids)
            {
                CollectionAssert.Contains(requests, Check(id));
                if (cached && id == ids[0]) CollectionAssert.DoesNotContain(requests, Put(id));
                else Assert.AreEqual(Put(id), requests[requests.IndexOf(Check(id)) + 1]);
            }
            Assert.AreEqual(cached ? 3 : 4, puts);
            Assert.IsEmpty(warnings);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void NoFreshMap(bool stale)
        {
            mapOption = null;
            AssemblyIds();
            if (stale) File.SetLastWriteTimeUtc(WriteMap(), DateTime.UtcNow.AddDays(-1));
            Upload();
            Assert.AreEqual(4, calls);
            Assert.AreEqual("duckpanel: no IL2CPP line map (LineNumberMappings.json) from this build; C# lines will be missing", warnings.Single());
        }

        [TestCase(null, false)]
        [TestCase("false", false)]
        [TestCase("true", true)]
        public void AndroidMaps(string option, bool stop)
        {
            mapOption = option;
            stopMap = stop;
            WriteMap();
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
                foreach (byte id in new byte[] { 1, 2 })
                {
                    using var entry = archive.CreateEntry(id + "/libil2cpp.so" + (id == 1 ? ".sym" : ".dbg")).Open();
                    byte[] bytes = Elf(".symtab", id);
                    entry.Write(bytes, 0, bytes.Length);
                }
            Android();
            Assert.AreEqual(option == "false" ? 4 : stop ? 6 : 8, calls);
            if (stop) StringAssert.Contains("503", warnings.Single());
            else Assert.IsEmpty(warnings);
            if (option == null)
                foreach (string id in new[] { "010dceb9a7263667", "020dceb9a7263667" })
                {
                    CollectionAssert.Contains(requests, Check(id));
                    CollectionAssert.Contains(requests, Put(id));
                }
        }

        [Test]
        public void ExportMap()
        {
            mapOption = "true";
            string path = WriteMap("unityLibrary/src/main/Il2CppOutputProject/Source/il2cppOutput/Symbols");
            Android(true, build);
            StringAssert.Contains(path, logs.Single());
            Assert.Zero(calls);
        }

        private static byte[] Elf(string section, byte first)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x464c457f);
            writer.Write((byte)2);
            writer.Write((byte)1);
            stream.Position = 40;
            writer.Write(256L);
            stream.Position = 58;
            writer.Write((ushort)64);
            writer.Write((ushort)4);
            writer.Write((ushort)1);
            byte[] names = Encoding.ASCII.GetBytes("\0" + section + "\0");
            stream.Position = 64;
            writer.Write(names);
            stream.Position = 128;
            writer.Write(4);
            writer.Write(8);
            writer.Write(3);
            writer.Write(0x00554e47);
            writer.Write(new byte[] { first, 13, 206, 185, 167, 38, 54, 103 });
            void Section(int nameOffset, int type, long offset, long size)
            {
                writer.Write(nameOffset);
                writer.Write(type);
                stream.Position += 16;
                writer.Write(offset);
                writer.Write(size);
                stream.Position += 24;
            }
            stream.Position = 320;
            Section(0, 3, 64, names.Length);
            Section(0, 7, 128, 24);
            Section(1, section == ".symtab" ? 2 : 1, 160, 24);
            stream.SetLength(512);
            return stream.ToArray();
        }

        private string Archive => Path.Combine(build, "Game-1-v1-release.symbols.zip");

        [Test]
        public void AndroidPrefersDebugInfoAndKeepsShortId()
        {
            byte[] full = Elf(".debug_info", 0xb3);
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
            {
                void Add(string file, byte[] bytes)
                {
                    using var entry = archive.CreateEntry("arm64-v8a/" + file).Open();
                    entry.Write(bytes, 0, bytes.Length);
                }
                Add("libil2cpp.so.sym", Elf(".symtab", 0xb3));
                Add("libil2cpp.so.dbg", full);
                Add("libother.so", Elf(".text", 1));
                Add("libbad.so", new byte[64]);
            }
            Android();
            Assert.AreEqual(2, calls, string.Join(",", logs));
            Assert.AreEqual(1, puts);
            Assert.AreEqual("libil2cpp.so", name);
            CollectionAssert.AreEqual(full, body);
            using var sha = SHA256.Create();
            Assert.AreEqual(string.Concat(sha.ComputeHash(full).Select(b => b.ToString("x2"))), fingerprint);
            StringAssert.Contains("(b30dceb9a7263667)", logs.Single());
            Assert.IsEmpty(warnings);
            reject = 401;
            Android();
            StringAssert.Contains("[redacted]", warnings.Single());
        }

        [Test]
        public void AndroidPublicSymbolsPerId()
        {
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
                foreach (byte id in new byte[] { 1, 2 })
                {
                    using var entry = archive.CreateEntry(id + "/libunity.so").Open();
                    byte[] bytes = Elf(".symtab", id);
                    entry.Write(bytes, 0, bytes.Length);
                }
            Android();
            Assert.AreEqual(2, puts);
            Assert.IsEmpty(warnings);
        }

        [TestCase("apk", true, 1, true)]
        [TestCase("apk", true, 2, false)]
        [TestCase("apk", false, 2, true)]
        [TestCase("aab", true, 1, true)]
        [TestCase("apk", true, 0, false)]
        [TestCase("apk", false, 0, true)]
        public void AndroidSymbolReuse(string extension, bool old, int packageId, bool upload)
        {
            string output = Path.Combine(build, "Game." + extension);
            using (var package = ZipFile.Open(output, ZipArchiveMode.Create))
            {
                if (packageId != 0)
                {
                    string prefix = extension == "aab" ? "base/" : "";
                    using var library = package.CreateEntry(prefix + "lib/arm64-v8a/libil2cpp.so").Open();
                    byte[] bytes = Elf(".text", (byte)packageId);
                    library.Write(bytes, 0, bytes.Length);
                }
            }
            using (var archive = ZipFile.Open(Archive, ZipArchiveMode.Create))
            {
                using var entry = archive.CreateEntry("arm64-v8a/libil2cpp.so.sym").Open();
                byte[] bytes = Elf(".symtab", 1);
                entry.Write(bytes, 0, bytes.Length);
            }
            if (old) File.SetLastWriteTimeUtc(Archive, DateTime.UtcNow.AddDays(-1));

            Android(output: output);
            if (upload)
            {
                Assert.AreEqual(1, puts, string.Join(",", logs));
                Assert.IsEmpty(warnings);
            }
            else
            {
                Assert.Zero(calls);
                StringAssert.Contains("no symbols.zip", warnings.Single());
            }
        }

        [Test]
        public void AndroidMissingOrStale()
        {
            File.WriteAllText(Archive, "old");
            File.SetLastWriteTimeUtc(Archive, DateTime.UtcNow.AddDays(-1));
            Android();
            StringAssert.Contains("Debug Symbols", warnings.Single());
            Assert.Zero(calls);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AndroidExport(bool flag)
        {
            Android(flag, flag ? null : build);
            StringAssert.Contains("CLI", logs.Single());
            Assert.IsEmpty(warnings);
            Assert.Zero(calls);
        }

        [Test]
        public void AndroidCorrupt()
        {
            File.WriteAllText(Archive, "bad");
            Assert.DoesNotThrow(() => Android());
            Assert.AreEqual(1, warnings.Count);
            Assert.Zero(calls);
        }

        [Test]
        public void UploadOnce()
        {
            Upload();
            Assert.AreEqual(2, calls, string.Join(",", logs));
            Assert.AreEqual("Game", name);
            CollectionAssert.AreEqual(File.ReadAllBytes(dwarf), body);
            StringAssert.Contains("uploaded Game", logs.Single());
            StringAssert.Contains("MB", logs.Single());
            Upload();
            Assert.AreEqual(1, puts);
            StringAssert.Contains("already there (ready)", logs.Last());
            Assert.IsEmpty(warnings);
        }

        [Test]
        public void TooLarge()
        {
            state = "too_large";
            Upload();
            StringAssert.Contains("too_large", warnings.Single());
            Assert.Zero(puts);
        }

        [Test]
        public void Disabled()
        {
            Upload(Token, "false");
            Assert.IsEmpty(logs);
            Upload(null);
            Assert.AreEqual("duckpanel: no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded", logs.Single());
            Assert.Zero(calls);
        }

        [TestCase(401, "bad token")]
        [TestCase(409, "billing limit")]
        [TestCase(503, "symbol conversion is not set up on this server")]
        public void Stop(int status, string reason)
        {
            reject = status;
            File.Copy(dwarf, dwarf + "2");
            Upload();
            StringAssert.Contains(reason, warnings.Single());
            if (status == 401)
                StringAssert.EndsWith("bad token [redacted]" + new string('x', 180), warnings.Single());
            Assert.AreEqual(status == 401 ? 1 : 2, calls);
        }

        [Test]
        public void RetryOnce()
        {
            for (int i = 0; i < 30; i++) window.Enqueue(DateTime.UtcNow);
            var timer = Stopwatch.StartNew();
            Upload();
            Assert.AreEqual(2, calls);
            Assert.GreaterOrEqual(timer.ElapsedMilliseconds, 1000);
            StringAssert.Contains("429", warnings.Single());
        }

        [Test]
        public void Sparse()
        {
            using (var file = File.OpenWrite(dwarf)) file.SetLength(2147483649L);
            Upload();
            Assert.Zero(calls);
            StringAssert.Contains("2 GiB", warnings.Single());
        }

        private static void Thin(string source, string arch, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            using var process = Process.Start(new ProcessStartInfo("xcrun",
                $"lipo \"{source}\" -thin {arch} -output \"{destination}\"") { UseShellExecute = false });
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode);
        }

        [Test]
        public void SmallestMatchingVariation()
        {
            File.Delete(dwarf);
            string universal = MakeSymbols("UnityPlayer", Path.Combine(root, "Variations", "universal"));
            string thin = universal.Replace("/universal/", "/arm64/");
            Thin(universal, "arm64", thin);
            Thin(Path.Combine(root, "UnityPlayer"), "arm64", Path.Combine(app, "player"));
            Assert.Less(new FileInfo(thin).Length, new FileInfo(universal).Length);

            Upload();

            Assert.AreEqual(1, puts);
            CollectionAssert.AreEqual(File.ReadAllBytes(thin), body);
        }

        [Test]
        public void DistinctMatchingVariations()
        {
            File.Delete(dwarf);
            string universal = MakeSymbols("UnityPlayer", Path.Combine(root, "fixture"));
            foreach (string arch in new[] { "arm64", "x86_64" })
                Thin(universal, arch, universal.Replace("/fixture/", "/Variations/" + arch + "/"));
            File.Copy(Path.Combine(root, "UnityPlayer"), Path.Combine(app, "player"));

            Upload();

            Assert.AreEqual(2, puts);
        }

        [Test]
        public void NonMatchingVariation()
        {
            File.Delete(dwarf);
            MakeSymbols("UnityPlayer", Path.Combine(root, "Variations", "mono"));
            File.Copy(Path.Combine(root, "Game"), Path.Combine(app, "player"));

            Upload();

            Assert.Zero(calls);
        }

        [Test]
        public void Variation()
        {
            Directory.Delete(Path.Combine(build, "Game.dSYM"), true);
            string universal = MakeSymbols("UnityPlayer", Path.Combine(root, "Variations", "mono"));
            Upload();
            Assert.Zero(calls);
            File.Copy(Path.Combine(root, "UnityPlayer"), Path.Combine(app, "player"));
            Upload();
            Assert.AreEqual(1, puts);
            Assert.AreEqual("UnityPlayer", name);
            CollectionAssert.AreEqual(File.ReadAllBytes(universal), body);
        }

        private static string Script => Path.Combine(UnityEditor.PackageManager.PackageInfo
            .FindForAssembly(typeof(SymbolUpload).Assembly).resolvedPath, "Editor", "upload-symbols.sh");

        // Runs the Xcode phase's uploader as Xcode would, with only the given duckpanel variables.
        private int Sh(string token = Token, string enabled = null, string path = null, string lineMap = null)
        {
            string script = Path.Combine(Directory.CreateDirectory(Path.Combine(build, "Duckpanel")).FullName,
                "upload-symbols.sh");
            File.Copy(Script, script, true);
            var info = new ProcessStartInfo("/bin/sh", $"\"{script}\" \"{url}\" \"{build}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string key in new[] { "DUCKPANEL_UPLOAD_TOKEN", "DUCKPANEL_UPLOAD_SYMBOLS", "DUCKPANEL_URL" })
                info.Environment.Remove(key);
            info.Environment.Remove("DUCKPANEL_UPLOAD_LINE_MAP");
            if (lineMap != null) info.Environment["DUCKPANEL_UPLOAD_LINE_MAP"] = lineMap;
            if (token != null) info.Environment["DUCKPANEL_UPLOAD_TOKEN"] = token;
            if (enabled != null) info.Environment["DUCKPANEL_UPLOAD_SYMBOLS"] = enabled;
            if (path != null) info.Environment["PATH"] = path + ":" + info.Environment["PATH"];
            using var process = Process.Start(info);
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            foreach (string line in (output + error.Result).Split('\n'))
                if (line.Length > 0) logs.Add(line);
            return process.ExitCode;
        }

        private string[] FrameworkIds()
        {
            MakeSymbols("UnityFramework", build);
            Directory.Move(Path.Combine(build, "UnityFramework.dSYM"),
                Path.Combine(build, "UnityFramework.framework.dSYM"));
            var ids = Uuids("UnityFramework");
            Assert.AreEqual(2, ids.Distinct().Count());
            return ids;
        }

        private const string IosSymbols = "Il2CppOutputProject/Source/il2cppOutput/Symbols";

        [TestCase(false)]
        [TestCase(true)]
        public void ShFrameworkMap(bool cached)
        {
            var ids = FrameworkIds();
            File.SetLastWriteTimeUtc(WriteMap(IosSymbols), DateTime.UtcNow.AddDays(-1));
            SymbolUploadIos.MarkMap(build, true);
            if (cached) existingMap = Hash + "-" + ids[0];
            Assert.AreEqual(0, Sh());
            StringAssert.StartsWith("/v1/symbols?name=", requests[3]);
            CollectionAssert.AreEqual(ids.SelectMany(id => cached && id == ids[0]
                ? new[] { Check(id) } : new[] { Check(id), Put(id) }).ToArray(), requests.Skip(4).ToArray());
            foreach (string id in ids)
            {
                string label = Map + " (" + id + ")";
                CollectionAssert.Contains(logs, "duckpanel: " + (cached && id == ids[0]
                    ? label + " already there (ready)" : "uploaded " + label));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ShRejectsPreviousExport(bool missing)
        {
            FrameworkIds();
            string path = WriteMap(IosSymbols);
            SymbolUploadIos.MarkMap(build, true);
            if (missing) SymbolUploadIos.MarkMap(build, false);
            else File.WriteAllText(path, "[]");
            Assert.AreEqual(0, Sh());
            Assert.AreEqual(4, calls);
            Assert.AreEqual("duckpanel: line map is from an earlier Unity build; not uploaded", logs.Skip(2).Single());
        }

        [Test]
        public void ShFrameworkMapUnavailable()
        {
            var ids = FrameworkIds();
            WriteMap(IosSymbols);
            SymbolUploadIos.MarkMap(build, true);
            stopMapCheck = true;
            Assert.AreEqual(0, Sh());
            Assert.AreEqual(Check(ids[0]), requests.Skip(4).Single());
            StringAssert.Contains("HTTP 503 unavailable [redacted]", logs.Last());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ShFrameworkMapSkipped(bool disabled)
        {
            FrameworkIds();
            if (disabled) WriteMap(IosSymbols);
            Assert.AreEqual(0, Sh(lineMap: disabled ? "FaLsE" : null));
            Assert.AreEqual(4, calls);
            if (disabled) Assert.AreEqual(2, logs.Count);
            else Assert.AreEqual("duckpanel: no IL2CPP line map in the Xcode project; C# lines will be missing",
                logs.Skip(2).Single());
        }

        [Test]
        public void ShUploadOnce()
        {
            Assert.AreEqual(0, Sh());
            Assert.AreEqual(2, calls, string.Join(",", logs));
            Assert.AreEqual("Game", name);
            CollectionAssert.AreEqual(File.ReadAllBytes(dwarf), body);
            StringAssert.Contains("uploaded Game", logs.Single());
            Assert.AreEqual(0, Sh());
            Assert.AreEqual(1, puts);
            Assert.AreEqual(3, calls);
            StringAssert.Contains("already there (ready)", logs.Last());
        }

        [Test]
        public void ShDisabled()
        {
            Assert.AreEqual(0, Sh(Token, "False"));
            Assert.IsEmpty(logs);
            Assert.AreEqual(0, Sh(null));
            Assert.AreEqual(0, Sh(" "));
            CollectionAssert.AreEqual(Enumerable.Repeat(
                "duckpanel: no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded", 2), logs);
            Assert.Zero(calls);
        }

        [TestCase(401, "bad token")]
        [TestCase(409, "billing limit")]
        [TestCase(503, "symbol conversion is not set up on this server")]
        public void ShStop(int status, string reason)
        {
            reject = status;
            File.Copy(dwarf, dwarf + "2");
            Assert.AreEqual(0, Sh());
            StringAssert.Contains(reason, logs.Single());
            StringAssert.Contains("HTTP " + status, logs.Single());
            if (status == 401)
                StringAssert.EndsWith("bad token [redacted]" + new string('x', 180), logs.Single());
            Assert.AreEqual(status == 401 ? 1 : 2, calls);
        }

        [Test]
        public void ShRetryOnce()
        {
            // Full window that expires during the wait.
            for (int i = 0; i < 30; i++) window.Enqueue(DateTime.UtcNow.AddSeconds(-59.5));
            var timer = Stopwatch.StartNew();
            Assert.AreEqual(0, Sh());
            Assert.GreaterOrEqual(timer.ElapsedMilliseconds, 1000);
            Assert.AreEqual(3, calls);
            Assert.AreEqual(1, puts);
            StringAssert.Contains("uploaded Game", logs.Single());
        }

        [Test]
        public void ShSparse()
        {
            using (var file = File.OpenWrite(dwarf)) file.SetLength(2147483649L);
            Assert.AreEqual(0, Sh());
            Assert.Zero(calls);
            StringAssert.Contains("2 GiB", logs.Single());
        }

        [Test]
        public void ShUnavailable()
        {
            closing = true;
            server.Close();
            Assert.AreEqual(0, Sh());
            Assert.AreEqual(1, logs.Count);
        }

        [Test]
        public void ShTokenNotOnCommandLine()
        {
            // A curl first on PATH records its arguments, as ps would show them.
            string bin = Path.Combine(root, "bin"), args = Path.Combine(root, "args");
            Directory.CreateDirectory(bin);
            string curl = Path.Combine(bin, "curl");
            File.WriteAllText(curl, "#!/bin/sh\nprintf '%s\\n' \"$@\" >> \"" + args + "\"\nexec /usr/bin/curl \"$@\"\n");
            using (var chmod = Process.Start("/bin/chmod", "+x \"" + curl + "\"")) chmod.WaitForExit();
            Assert.AreEqual(0, Sh(Token, null, bin));
            Assert.AreEqual(1, puts, string.Join(",", logs));
            string recorded = File.ReadAllText(args);
            StringAssert.DoesNotContain(Token, recorded);
            // The header file is gone after the run.
            foreach (string line in recorded.Split('\n').Where(l => l.StartsWith("@")))
                Assert.IsFalse(File.Exists(line.Substring(1)), line);
            StringAssert.Contains("@", recorded);
            // It talks only to the given URL and never follows a redirect.
            string[] lines = recorded.Split('\n');
            Assert.AreEqual(2, lines.Count(l => l.StartsWith("http")));
            foreach (string line in lines.Where(l => l.StartsWith("http")))
                StringAssert.StartsWith(url + "/v1/", line);
            CollectionAssert.DoesNotContain(lines, "-L");
            CollectionAssert.DoesNotContain(lines, "--location");
            CollectionAssert.DoesNotContain(lines, "--location-trusted");
        }

        [Test]
        public void Unavailable()
        {
            closing = true;
            server.Close();
            url += "/" + Token;
            Assert.DoesNotThrow(() => Upload());
            Assert.AreEqual(1, warnings.Count);
        }
    }
}
#endif
