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
            string arch = file == "UnityPlayer" ? "-arch arm64 -arch x86_64" : "";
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
                return hash == fingerprint || state != null
                    ? (200, "{\"state\":\"" + (state ?? "ready") + "\"}") : (404, "");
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
            if (hash == fingerprint) return (200, "");
            fingerprint = hash;
            return (202, "");
        }

        private void Upload(string token = Token, string enabled = null)
        {
            SymbolUpload.Run(build, app, root, key => key switch
            {
                "DUCKPANEL_UPLOAD_TOKEN" => token,
                "DUCKPANEL_URL" => url,
                "DUCKPANEL_UPLOAD_SYMBOLS" => enabled,
                _ => null
            }, (line, warning) =>
            {
                logs.Add(line);
                if (warning) warnings.Add(line);
            });
        }

        private void Android(bool export = false, string output = null)
        {
            SymbolUpload.RunAndroid(output ?? Path.Combine(build, "Game.aab"), DateTime.UtcNow.AddMinutes(-1),
                export, key => key == "DUCKPANEL_UPLOAD_TOKEN" ? Token : key == "DUCKPANEL_URL" ? url : null,
                (line, warning) =>
                {
                    logs.Add(line);
                    if (warning) warnings.Add(line);
                });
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
        private int Sh(string token = Token, string enabled = null, string path = null)
        {
            var info = new ProcessStartInfo("/bin/sh", $"\"{Script}\" \"{url}\" \"{build}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string key in new[] { "DUCKPANEL_UPLOAD_TOKEN", "DUCKPANEL_UPLOAD_SYMBOLS", "DUCKPANEL_URL" })
                info.Environment.Remove(key);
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
