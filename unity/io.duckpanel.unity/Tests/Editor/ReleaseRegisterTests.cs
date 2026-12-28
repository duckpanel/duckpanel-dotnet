#if UNITY_EDITOR_OSX || !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Duckpanel.Unity.Editor;
using NUnit.Framework;
using UnityEditor;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Duckpanel.Unity.Tests
{
    public class ReleaseRegisterCommitTests
    {
        const string Token = "fixture-secret";
        string root, project, url, body, method, path, auth, contentType;
        readonly Dictionary<string, string> env = new Dictionary<string, string>();
        readonly List<(string line, bool warning)> logs = new List<(string, bool)>();
        int calls;
        volatile bool closing;

        [SetUp]
        public void Setup()
        {
            project = root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            url = "http://127.0.0.1:" + ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            calls = 0;
            logs.Clear();
            env.Clear();
            env["DUCKPANEL_URL"] = url;
            env["DUCKPANEL_UPLOAD_TOKEN"] = Token;
        }

        [TearDown]
        public void Cleanup()
        {
            Directory.Delete(root, true);
            foreach (var log in logs) StringAssert.DoesNotContain(Token, log.line);
        }

        void Run(int status = 201, BuildTarget target = BuildTarget.StandaloneWindows64,
            string version = "1", bool development = false)
        {
            using var server = new HttpListener();
            server.Prefixes.Add(url + "/");
            server.Start();
            closing = false;
            var worker = Task.Run(() =>
            {
                while (!closing)
                {
                    HttpListenerContext context;
                    try { context = server.GetContext(); }
                    catch (Exception) when (closing) { return; }
                    calls++;
                    var request = context.Request;
                    method = request.HttpMethod;
                    path = request.RawUrl;
                    auth = request.Headers["Authorization"];
                    contentType = request.ContentType;
                    body = new StreamReader(request.InputStream).ReadToEnd();
                    if (status == 0) continue;
                    using var response = context.Response;
                    response.StatusCode = status;
                    if (status == 302 && calls == 1) response.RedirectLocation = url + "/other";
                    response.ContentLength64 = 0;
                }
            });
            ReleaseBuild.Run(target, development, version, () => 12, () => "13", () => "14", () => "15",
                project, key => env.TryGetValue(key, out var value) ? value : null,
                (line, warning) => logs.Add((line, warning)), status == 0 ? 2000 : 5000);
            closing = true;
            server.Close();
            worker.GetAwaiter().GetResult();
        }

        [TestCase(BuildTarget.Android, "1 (12)")]
        [TestCase(BuildTarget.iOS, "1 (13)")]
        [TestCase(BuildTarget.tvOS, "1 (14)")]
        [TestCase(BuildTarget.StandaloneOSX, "1 (15)")]
        [TestCase(BuildTarget.StandaloneWindows64, "1")]
        public void Registers(BuildTarget target, string name)
        {
            Run(target: target);
            Assert.AreEqual(1, calls);
            Assert.AreEqual("PUT", method);
            Assert.AreEqual(ReleaseRegister.Path(name), path);
            Assert.AreEqual("Bearer " + Token, auth);
            Assert.AreEqual("application/json", contentType);
            Assert.AreEqual("{}", body);
            Assert.AreEqual(("duckpanel: release " + name + " registered", false), logs.Single());
        }

        [Test]
        public void OverrideWithoutSymbols()
        {
            env["DUCKPANEL_UPLOAD_SYMBOLS"] = "false";
            env["DUCKPANEL_RELEASE"] = "custom";
            Run(200, BuildTarget.Android);
            Assert.AreEqual(1, calls);
            Assert.AreEqual("/v1/releases/custom", path);
            Assert.AreEqual(("duckpanel: release custom registered", false), logs.Single());
        }

        [TestCase(401)]
        [TestCase(429)]
        [TestCase(500)]
        [TestCase(302)]
        [TestCase(0)]
        public void WarnsOnce(int status)
        {
            env["DUCKPANEL_RELEASE"] = Token;
            env["DUCKPANEL_URL"] += "/" + Token;
            var timer = Stopwatch.StartNew();
            Run(status);
            if (status == 0) Assert.Less(timer.ElapsedMilliseconds, 9000);
            Assert.AreEqual(1, calls);
            Assert.IsTrue(logs.Single().warning);
            StringAssert.Contains(status == 0 ? "no answer" : "HTTP " + status, logs.Single().line);
        }
        [Test]
        public void DefaultTimeout() =>
            Assert.AreEqual(10000, typeof(ReleaseBuild).GetMethod("Run",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .GetParameters().Single(p => p.Name == "timeoutMs").DefaultValue);

        [TestCase(true, "1")]
        [TestCase(false, "")]
        public void Skips(bool development, string version)
        {
            Run(target: BuildTarget.Android, development: development, version: version);
            Assert.Zero(calls);
            Assert.IsEmpty(logs);
        }

        [Test]
        public void MissingToken()
        {
            env.Remove("DUCKPANEL_UPLOAD_TOKEN");
            Run();
            Assert.Zero(calls);
            Assert.IsFalse(logs.Single().warning);
        }

        [TestCase("https://example.com?x=1")]
        [TestCase("https://example.com#f")]
        [TestCase("example.com")]
        public void BadAddress(string address)
        {
            env["DUCKPANEL_URL"] = address;
            WarnsWithoutRequest();
        }

        [Test]
        public void InvalidToken()
        {
            env["DUCKPANEL_UPLOAD_TOKEN"] = Token + "\ninvalid";
            WarnsWithoutRequest();
        }

        [Test]
        public void TooLong()
        {
            env["DUCKPANEL_RELEASE"] = new string('a', 201);
            WarnsWithoutRequest();
        }

        void WarnsWithoutRequest()
        {
            Run();
            Assert.Zero(calls);
            Assert.IsTrue(logs.Single().warning);
        }

        string Git(string args, string author = "Test")
        {
            var start = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true
            };
            start.Environment.Remove("GIT_DIR");
            start.Environment.Remove("GIT_WORK_TREE");
            foreach (var role in new[] { "AUTHOR", "COMMITTER" })
            {
                start.Environment["GIT_" + role + "_NAME"] = author;
                start.Environment["GIT_" + role + "_EMAIL"] = "test@example.invalid";
                start.Environment["GIT_" + role + "_DATE"] = "2026-12-28T10:02:11+01:00";
            }
            start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            using var process = Process.Start(start);
            var result = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            Assert.Zero(process.ExitCode, args);
            return result;
        }

        string Init()
        {
            Git("init -b game/test");
            Git("commit --allow-empty -m base");
            return Git("rev-parse HEAD");
        }

        readonly List<(string method, string path, string auth, string encoding, Map json)> requests =
            new List<(string, string, string, string, Map)>();

        void Replay(string get, string put)
        {
            var fixtures = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath,
                "../../../test/fixtures/release-commits"));
            requests.Clear();
            using var server = new HttpListener();
            server.Prefixes.Add(url + "/");
            server.Start();
            closing = false;
            var worker = Task.Run(() =>
            {
                while (!closing)
                {
                    HttpListenerContext context;
                    try { context = server.GetContext(); }
                    catch (Exception) when (closing) { return; }
                    var request = context.Request;
                    var encoding = request.Headers["Content-Encoding"];
                    bool gzip = encoding == "gzip";
                    bool lookup = request.HttpMethod == "GET";
                    using var input = gzip ? (Stream)new System.IO.Compression.GZipStream(request.InputStream,
                        System.IO.Compression.CompressionMode.Decompress) : request.InputStream;
                    var json = lookup ? null : (Map)Json.Read(new StreamReader(input).ReadToEnd());
                    requests.Add((request.HttpMethod, request.RawUrl, request.Headers["Authorization"], encoding, json));
                    var answer = lookup ? get : gzip ? put : "02";
                    if (answer == "timeout") continue;
                    using var response = context.Response;
                    string data = "";
                    if (answer.StartsWith("{"))
                    {
                        response.StatusCode = 200;
                        data = answer;
                    }
                    else if (answer.Length == 3) response.StatusCode = int.Parse(answer);
                    else
                    {
                        var lines = File.ReadAllLines(Directory.GetFiles(fixtures, answer + "-*.answer.json").Single());
                        response.StatusCode = int.Parse(lines[0].Split(' ')[1]);
                        data = string.Join("\n", lines.Skip(1));
                    }
                    var bytes = System.Text.Encoding.UTF8.GetBytes(data);
                    response.ContentLength64 = bytes.Length;
                    response.OutputStream.Write(bytes, 0, bytes.Length);
                }
            });
            ReleaseBuild.Run(BuildTarget.StandaloneWindows64, false, "1", null, null, null, null,
                project, key => env.TryGetValue(key, out var value) ? value : null,
                (line, warning) => logs.Add((line, warning)), 10000,
                get == "timeout" ? 250 : 5000, put == "timeout" ? 250 : 5000);
            closing = true;
            server.Close();
            worker.GetAwaiter().GetResult();
            Assert.AreEqual(("duckpanel: release 1 registered", false), logs.Last());
            foreach (var log in logs)
            {
                StringAssert.DoesNotContain(Token, log.line);
                StringAssert.DoesNotContain("test@example.invalid", log.line);
            }
            foreach (var r in requests) Assert.IsTrue(r.auth == "Bearer " + Token);
        }

        [TestCase("02"), TestCase("05"), TestCase("07"), TestCase("08"), TestCase("09"), TestCase("14")]
        public void Upload(string answer)
        {
            var id = Init();
            Replay("01", answer);
            Assert.AreEqual(2, requests.Count);
            Assert.AreEqual("GET", requests[0].method);
            Assert.AreEqual("/v1/release-commits?branch=game%2Ftest", requests[0].path);
            Assert.AreEqual("PUT", requests[1].method);
            Assert.AreEqual("/v1/releases/1", requests[1].path);
            Assert.AreEqual("gzip", requests[1].encoding);
            var json = requests[1].json;
            Assert.AreEqual(id, json["commit"]);
            Assert.AreEqual(true, json["commits_partial"]);
            var commit = (Map)((List<object>)json["commits"]).Single();
            Assert.AreEqual(id, commit["id"]);
            Assert.AreEqual("Test", ((Map)commit["author"])["name"]);
            Assert.IsTrue((string)((Map)commit["author"])["email"] == "test@example.invalid");
            Assert.AreEqual("2026-12-28T10:02:11+01:00", commit["time"]);
            Assert.AreEqual("base", commit["message"]);
            Assert.IsEmpty((List<object>)commit["files"]);
            Assert.AreEqual(1, logs.Count);
        }

        [Test]
        public void FileNamedHead()
        {
            Init();
            File.WriteAllText(Path.Combine(root, "HEAD"), "text");
            Git("add -- HEAD");
            Git("commit -m file");
            var json = (Map)Json.Read(ReleaseBuild.History(root, Array.Empty<string>(),
                Stopwatch.StartNew(), 5000, "{}"));
            var commit = (Map)((List<object>)json["commits"]).Single();
            Assert.AreEqual("HEAD", ((List<object>)commit["files"]).Single());
        }

        void WithLogScript(string script)
        {
            var git = Path.Combine(root, "git");
            File.WriteAllText(git, "#!/bin/sh\ncase \" $* \" in\n*' log '*) " + script +
                ";;\nesac\nexec /usr/bin/git \"$@\"\n");
            using var chmod = Process.Start("/bin/chmod", $"+x \"{git}\"");
            chmod.WaitForExit();
            var original = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + original);
                Replay("01", "02");
            }
            finally { Environment.SetEnvironmentVariable("PATH", original); }
        }

        [Test]
        public void OverridesLocalLogConfig()
        {
            Init();
            Git("config log.showSignature true");
            Git("config i18n.logOutputEncoding ISO-8859-1");
            Git("commit --allow-empty -m café");
            WithLogScript("echo \"$*\" > args");
            StringAssert.Contains("-c log.showSignature=false -c i18n.logOutputEncoding=UTF-8 log ",
                File.ReadAllText(Path.Combine(root, "args")));
            var commit = (Map)((List<object>)requests[1].json["commits"]).Single();
            Assert.AreEqual("café", commit["message"]);
        }

        static string SpecialText => new string(Enumerable.Range(1, 29).Select(i => (char)i).ToArray())
            + "\u007f\u2028\\u0041\"\\東京";

        [TestCase(0)]
        [TestCase(30)]
        [TestCase(31)]
        public void AuthorControls(int separator)
        {
            var id = Init();
            // Git removes line feeds from identities. Supply the raw log record to exercise every character.
            var author = "Test" + SpecialText + "😀" + (separator == 0 ? "" : ((char)separator).ToString());
            File.WriteAllText(Path.Combine(root, "record"), "\u001e" + id + "\u001f" + author +
                "\u001ftest@example.invalid\u001f2026-12-28T10:02:11+01:00\u001fbase\u001f\0");
            WithLogScript("exec cat record");
            if (separator == 0)
            {
                var commit = (Map)((List<object>)requests[1].json["commits"]).Single();
                Assert.AreEqual(author, ((Map)commit["author"])["name"]);
            }
            else
            {
                Plain(2);
                Assert.AreEqual(2, logs.Count);
                Assert.AreEqual(("duckpanel: commit list not sent (git)", true), logs.First());
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TrimsTrailingCrLfAfterCut(bool atLimit)
        {
            Init();
            const string text = "first\r\nsecond";
            var expected = atLimit ? text.PadRight(3996, 'x') : text;
            var message = expected + "\r\n\r\n" + (atLimit ? "extra" : "");
            File.WriteAllText(Path.Combine(root, "message"), message);
            Git("commit --allow-empty --cleanup=verbatim -F message");
            Replay("01", "02");
            var commit = (Map)((List<object>)requests[1].json["commits"]).Single();
            Assert.AreEqual(expected, commit["message"]);
        }

        [Test]
        public void TextRoundTrip()
        {
            var id = Init();
            Git("checkout --detach");
            env["GITHUB_HEAD_REF"] = new string(Enumerable.Range(1, 31).Select(i => (char)i).ToArray());
            var files = new[] { "a\"b", "a\\b", "a\tb", "東京😀.txt", "a\nb" };
            foreach (var file in files) File.WriteAllText(Path.Combine(root, file), "text");
            Git("add .");
            var message = ("Test" + SpecialText).PadRight(3999, 'x') + "😀";
            File.WriteAllText(Path.Combine(root, "message"), message + "extra");
            const string author = "Test \"\\ 東京😀";
            Git("commit --cleanup=verbatim -F message", author);
            Replay("{\"commits\":[\"bad\",\"" + id + "\"]}", "02");
            var json = requests[1].json;
            Assert.AreEqual(env["GITHUB_HEAD_REF"], json["branch"]);
            Assert.AreEqual(false, json["commits_partial"]);
            var commit = (Map)((List<object>)json["commits"]).Single();
            Assert.AreEqual(author, ((Map)commit["author"])["name"]);
            Assert.AreEqual(message, commit["message"]);
            CollectionAssert.AreEquivalent(files, (List<object>)commit["files"]);
        }

        void Plain(int count)
        {
            Assert.AreEqual(count, requests.Count);
            var plain = requests.Last();
            Assert.AreEqual("PUT", plain.method);
            Assert.IsNull(plain.encoding);
            Assert.IsFalse(plain.json.ContainsKey("commits"));
            Assert.IsFalse(plain.json.ContainsKey("commits_partial"));
        }

        [TestCase("10", "02", "HTTP 401")]
        [TestCase("11", "02", "HTTP 429")]
        [TestCase("500", "02", "HTTP 500")]
        [TestCase("timeout", "02", "no answer")]
        [TestCase("{}", "02", "no answer")]
        [TestCase("{\"commits\":[42]}", "02", "no answer")]
        [TestCase("oversize", "02", "no answer")]
        [TestCase("01", "13", "HTTP 400")]
        [TestCase("01", "12", "HTTP 413")]
        [TestCase("01", "15", "HTTP 415")]
        [TestCase("01", "429", "HTTP 429")]
        [TestCase("01", "500", "HTTP 500")]
        [TestCase("01", "timeout", "no answer")]
        [TestCase("01", "record", "git")]
        [TestCase("01", "git", "git")]
        [TestCase("01", "large", "too large")]
        public void Fallback(string get, string put, string reason)
        {
            Init();
            if (put == "record") Git("commit --allow-empty -m broken\u001emessage");
            if (put == "git") Git("commit --allow-empty -m broken\x1fmessage");
            if (put == "large")
            {
                var random = new System.Random(42);
                var bytes = new byte[90];
                for (int i = 0; i < 3400; i++)
                {
                    random.NextBytes(bytes);
                    File.WriteAllText(Path.Combine(root, Convert.ToBase64String(bytes).Replace('/', '_')), "");
                }
                Git("add .");
                Git("commit -m large");
            }
            if (get == "oversize") get = "{\"commits\":[]}" + new string(' ', 65536);
            Replay(get, put);
            Assert.AreEqual("GET", requests.First().method);
            bool attempted = get == "01" && put != "git" && put != "record" && put != "large";
            Plain(attempted ? 3 : 2);
            if (attempted) Assert.AreEqual("gzip", requests[1].encoding);
            Assert.AreEqual(2, logs.Count);
            Assert.AreEqual(("duckpanel: commit list not sent (" + reason + ")", true), logs.First());
        }

        [Test]
        public void FirstTwentyOnly()
        {
            var id = Init();
            var ids = string.Concat(Enumerable.Repeat("\"invalid\",", 20));
            Replay("{\"commits\":[" + ids + "\"" + id + "\"]}", "02");
            Assert.AreEqual(true, requests[1].json["commits_partial"]);
        }

        [Test]
        public void NoGetForCiCommitWithoutHead()
        {
            var git = Path.Combine(root, "git");
            File.WriteAllText(git, "#!/bin/sh\nif [ \"$2\" = HEAD:./ ]; then echo tracked; else exit 1; fi\n");
            using var chmod = Process.Start("/bin/chmod", $"+x \"{git}\"");
            chmod.WaitForExit();
            env["GITHUB_SHA"] = new string('a', 40);
            var original = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", root);
                Replay("01", "02");
                Plain(1);
                Assert.AreEqual(env["GITHUB_SHA"], requests.Single().json["commit"]);
                Assert.AreEqual(1, logs.Count);
            }
            finally { Environment.SetEnvironmentVariable("PATH", original); }
        }

        [Test]
        public void AlreadyRegistered()
        {
            var id = Init();
            Git("checkout --detach");
            Replay("{\"commits\":[\"" + id + "\"]}", "02");
            Plain(2);
            Assert.AreEqual("/v1/release-commits", requests.First().path);
            Assert.AreEqual(1, logs.Count);
        }

        [TestCase("missing"), TestCase("outside"), TestCase("untracked"), TestCase("disabled")]
        public void NoGet(string mode)
        {
            if (mode != "outside") Init();
            if (mode == "untracked") project = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            if (mode == "disabled") env["DUCKPANEL_UPLOAD_COMMITS"] = "FaLsE";
            var original = Environment.GetEnvironmentVariable("PATH");
            try
            {
                if (mode == "missing") Environment.SetEnvironmentVariable("PATH", root);
                Replay("01", "02");
                Plain(1);
                Assert.AreEqual(1, logs.Count);
            }
            finally { Environment.SetEnvironmentVariable("PATH", original); }
        }

        [Test]
        public void History()
        {
            var first = Init();
            Git("checkout -b side");
            Git("commit --allow-empty -m side");
            var side = Git("rev-parse HEAD");
            Git("checkout game/test");
            Git("commit --allow-empty -m next");
            var next = Git("rev-parse HEAD");
            Map Read(params string[] ids) => (Map)Json.Read(ReleaseBuild.History(project, ids,
                Stopwatch.StartNew(), 5000, "{\"commit\":\"test\"}"));
            var linear = Read(side, first);
            Assert.AreEqual(false, linear["commits_partial"]);
            Assert.AreEqual(next, ((Map)((List<object>)linear["commits"]).Single())["id"]);
            Assert.IsNull(ReleaseBuild.History(project, new[] { next }, Stopwatch.StartNew(), 5000, "{}"));
            Git("merge --no-ff side -m merge");
            Assert.AreEqual(3, ((List<object>)Read(first)["commits"]).Count);
            Assert.AreEqual(true, Read()["commits_partial"]);
            Assert.AreEqual(1, ((List<object>)Read()["commits"]).Count);
            Git("clone --depth 1 file://" + root + " clone");
            project = Path.Combine(root, "clone");
            Assert.AreEqual(true, Read(first)["commits_partial"]);
        }

        [Test]
        public void GitLookupsShareTimeout()
        {
            var git = Path.Combine(root, "git");
            File.WriteAllText(git, "#!/bin/sh\necho \"$GIT_TERMINAL_PROMPT:$GIT_OPTIONAL_LOCKS\" >> lookups\n" +
                "if [ \"$2\" = HEAD:./ ]; then echo tracked; else exec sleep 6; fi\n");
            using var chmod = Process.Start("/bin/chmod", $"+x \"{git}\"");
            chmod.WaitForExit();
            var original = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + original);
                var timer = Stopwatch.StartNew();
                Run();
                Assert.Less(timer.ElapsedMilliseconds, 7000);
                Assert.AreEqual(1, calls);
                Assert.AreEqual(new[] { "0:0", "0:0" }, File.ReadAllLines(Path.Combine(root, "lookups")));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", original);
            }
        }

        [TestCase("root")]
        [TestCase("tracked")]
        [TestCase("untracked")]
        [TestCase("none")]
        public void Sources(string layout)
        {
            if (layout != "root") project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var tracked = layout == "root" || layout == "tracked";
            if (layout != "none")
            {
                Git("init -b game --object-format=sha1");
                Git("config user.name Test");
                Git("config user.email test@example.com");
                Git("remote add origin git@github.com:acme/game.git");
                File.WriteAllText(Path.Combine(tracked ? project : root, "file.txt"), "test");
                Git("add -f .");
                Git("-c commit.gpgsign=false commit -m test");
            }
            env["DUCKPANEL_UPLOAD_COMMITS"] = "false";
            env["GITHUB_SHA"] = new string('a', 40);
            env["GITHUB_HEAD_REF"] = "ci";
            env["GITHUB_SERVER_URL"] = "https://github.com";
            env["GITHUB_REPOSITORY"] = "acme/ci";
            Run();
            Assert.AreEqual(1, calls);
            Assert.AreEqual(new Map
            {
                ["commit"] = tracked ? Git("rev-parse HEAD") : env["GITHUB_SHA"],
                ["branch"] = tracked ? "game" : "ci",
                ["repository"] = tracked ? "https://github.com/acme/game" : "https://github.com/acme/ci"
            }, Json.Read(body));
        }
    }

    public class ReleaseRegisterTests
    {
        Map cases;

        [TestCase("", "https://example.com/game")]
        [TestCase(null, "https://example.com/game")]
        [TestCase("../app", null)]
        public void OnlyMissingOriginUsesEnvironment(string remote, string expected)
        {
            var fields = ReleaseRegister.Sources(default, true, (null, null, remote),
                key => key == "CI_PROJECT_URL" ? "https://example.com/game" : null);
            Assert.AreEqual(expected, fields.repository);
        }

        [Test]
        public void EscapesPathBytes()
        {
            Assert.AreEqual("/v1/releases/%21%27%28%29%2A%EF%BF%BD", ReleaseRegister.Path("!'()*\ud800"));
        }

        [Test]
        public void EscapesBody()
        {
            const string text = "\"\\\n\t\u0001/東京";
            var body = ReleaseRegister.Body((null, text, null), null);
            Assert.AreEqual(text, ((Map)Json.Read(body))["branch"]);
            StringAssert.Contains("\\u000A", body);
        }

        [Test]
        public void EscapesLoneSurrogate()
        {
            Assert.AreEqual("{\"branch\":\"\\uD800\"}", ReleaseRegister.Body((null, "\ud800", null), null));
        }

        [TestCase(" https://example.com")]
        [TestCase("https://example.com/ ")]
        [TestCase("https://example.com/a b")]
        [TestCase("https://example.com/?")]
        [TestCase("https://example.com/#")]
        public void InvalidAddress(string address) => Assert.IsNull(ReleaseRegister.Base(address));

        [OneTimeSetUp]
        public void LoadCases()
        {
            var root = Environment.GetEnvironmentVariable("DUCKPANEL_CONTRACT");
            Assert.IsFalse(string.IsNullOrEmpty(root), "Set DUCKPANEL_CONTRACT to the contract checkout");
            var path = Path.Combine(root, "fixtures", "release-cases.json");
            Assert.IsTrue(File.Exists(path), "Missing release cases at " + path);
            cases = (Map)Json.Read(File.ReadAllText(path));
        }

        IEnumerable<Map> Rows(string key) => ((List<object>)cases[key]).Cast<Map>();

        static string Value(Map map, string key)
        {
            map.TryGetValue(key, out var value);
            return value is Map repeat
                ? string.Concat(Enumerable.Repeat((string)repeat["repeat"], Convert.ToInt32(repeat["times"])))
                : value as string;
        }

        [Test]
        public void Paths()
        {
            foreach (var row in Rows("paths"))
                Assert.AreEqual(row["path"], ReleaseRegister.Path(Value(row, "release")));
        }

        [Test]
        public void Names()
        {
            foreach (var row in Rows("names"))
            {
                var name = string.Concat(Enumerable.Repeat(Value(row, "character") ?? "a", Convert.ToInt32(row["length"])));
                Assert.AreEqual(row["registered"], ReleaseRegister.Registers(name));
            }
        }

        [Test]
        public void Repositories()
        {
            foreach (var row in Rows("repositories"))
                Assert.AreEqual(row["repository"], ReleaseRegister.Repository(Value(row, "remote")));
        }

        [Test]
        public void Addresses()
        {
            foreach (var row in Rows("addresses"))
                Assert.AreEqual(row["base"], ReleaseRegister.Base(Value(row, "address")));
        }

        static (string commit, string branch, string repository) Fields(Map map) =>
            (Value(map, "commit"), Value(map, "branch"), Value(map, "repository"));

        [TestCase("commit_variables")]
        [TestCase("branch_variables")]
        public void VariableOrder(string key)
        {
            var env = new Dictionary<string, string>();
            int index = 0;
            foreach (string variable in ((List<object>)cases[key]).AsEnumerable().Reverse())
            {
                env[variable] = (++index).ToString().PadLeft(40, '0');
                var fields = ReleaseRegister.Sources(default, false, default,
                    name => env.TryGetValue(name, out var value) ? value : null);
                Assert.AreEqual(env[variable], key == "commit_variables" ? fields.commit : fields.branch, variable);
            }
        }

        [Test]
        public void Sources()
        {
            foreach (var row in Rows("sources"))
            {
                var git = (Map)row["git"];
                bool tracked = !git.ContainsKey("tracked") || (bool)git["tracked"];
                Assert.AreEqual(Fields((Map)row["expect"]), ReleaseRegister.Sources(
                    Fields((Map)row["options"]), tracked, Fields(git), key => Value((Map)row["env"], key)));
            }
        }

        static string Body(Map values) => ReleaseRegister.Body(Fields(values), Value(values, "update_id"));

        [Test]
        public void Bodies()
        {
            foreach (var row in Rows("bodies"))
            {
                var expected = (Map)row["body"];
                Assert.AreEqual(expected.Keys.ToDictionary(k => k, k => (object)Value(expected, k)),
                    Json.Read(Body((Map)row["values"])));
            }
        }

        [Test]
        public void Request()
        {
            var expected = (Map)cases["request"];
            var headers = (Map)expected["headers"];
            var release = Rows("paths").Single(row => Equals(row["path"], expected["path"]));
            using (var request = ReleaseRegister.Request("https://example.com", Value(release, "release"),
                "<upload token>", Body((Map)expected["body"])))
            {
                Assert.AreEqual(expected["method"], request.Method.Method);
                StringAssert.EndsWith((string)expected["path"], request.RequestUri.OriginalString);
                Assert.AreEqual(headers["authorization"], request.Headers.Authorization.ToString());
                Assert.AreEqual(headers["content-type"], request.Content.Headers.ContentType.ToString());
                Assert.AreEqual(expected["body"], Json.Read(request.Content.ReadAsStringAsync().Result));
            }
        }
    }
}
#endif
