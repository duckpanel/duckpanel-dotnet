#if UNITY_EDITOR_OSX || !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Duckpanel.Unity.Editor;
using NUnit.Framework;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Duckpanel.Unity.Tests
{
    public class ReleaseRegisterTests
    {
        Map cases;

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
