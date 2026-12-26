using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using Debug = UnityEngine.Debug;

namespace Duckpanel.Unity.Editor
{
    internal static class ReleaseRegister
    {
        internal static string Path(string name)
        {
            var path = new StringBuilder("/v1/releases/");
            foreach (byte b in Encoding.UTF8.GetBytes(name))
            {
                char c = (char)b;
                if (c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || "-._~".Contains(c))
                    path.Append(c);
                else path.Append('%').Append(b.ToString("X2"));
            }
            return path.ToString();
        }

        static bool Fits(string value, int limit) =>
            !string.IsNullOrEmpty(value) && value.Count(c => !char.IsLowSurrogate(c)) <= limit;

        internal static bool Registers(string name) => Fits(name, 200);

        static bool Http(Uri uri) => uri.Scheme == "http" || uri.Scheme == "https";

        internal static string Base(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && Http(uri) &&
            !address.Any(c => char.IsWhiteSpace(c) || c == '?' || c == '#') ? address.TrimEnd('/') : null;

        internal static string Repository(string remote)
        {
            if (string.IsNullOrEmpty(remote)) return null;
            remote = Regex.Replace(remote, @"^[^@:/\s]+@([^@:/\s]+):", "https://$1/");
            if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Host == "") return null;

            string origin;
            if (Http(uri)) origin = uri.Scheme + "://" + uri.Authority;
            else if (uri.Scheme == "ssh" || uri.Scheme == "git") origin = "https://" + uri.Host;
            else return null;

            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith(".git", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 4);
            return origin + path;
        }

        static string Hash(string value) =>
            value != null && (value.Length == 40 || value.Length == 64) && value.All(Uri.IsHexDigit)
                ? value.ToLowerInvariant() : null;

        static string Present(string value) => string.IsNullOrEmpty(value) ? null : value;

        internal static (string commit, string branch, string repository) Sources(
            (string commit, string branch, string repository) options, bool tracked,
            (string commit, string branch, string repository) git, Func<string, string> env)
        {
            if (!tracked) git = default;
            string First(params string[] keys) => keys.Select(env).FirstOrDefault(v => !string.IsNullOrEmpty(v));

            var commit = Present(options.commit) ?? Hash(git.commit) ?? Hash(First(
                "GITHUB_SHA", "CI_COMMIT_SHA", "VERCEL_GIT_COMMIT_SHA", "CF_PAGES_COMMIT_SHA",
                "BITBUCKET_COMMIT", "CIRCLE_SHA1", "BUILDKITE_COMMIT", "BITRISE_GIT_COMMIT",
                "EAS_BUILD_GIT_COMMIT_HASH"));
            var branch = Present(options.branch) ?? Present(git.branch) ?? First(
                "GITHUB_HEAD_REF", "CI_MERGE_REQUEST_SOURCE_BRANCH_NAME", "CI_COMMIT_BRANCH",
                "VERCEL_GIT_COMMIT_REF", "CF_PAGES_BRANCH", "BITBUCKET_BRANCH", "CIRCLE_BRANCH",
                "BITRISE_GIT_BRANCH");
            var remote = Present(options.repository) ?? Present(git.repository);
            if (remote == null)
            {
                var server = Present(env("GITHUB_SERVER_URL"));
                var repo = Present(env("GITHUB_REPOSITORY"));
                remote = server != null && repo != null ? server.TrimEnd('/') + "/" + repo : env("CI_PROJECT_URL");
            }
            return (commit, branch, Repository(remote));
        }

        internal static string Body((string commit, string branch, string repository) fields, string updateId)
        {
            var json = new StringBuilder("{");
            void Add(string key, string value)
            {
                if (!Fits(value, 500)) return;
                if (json.Length > 1) json.Append(',');
                json.Append('"').Append(key).Append("\":\"");
                foreach (char c in value)
                {
                    if (c == '"' || c == '\\' || c < ' ' || char.IsSurrogate(c))
                        json.Append("\\u").Append(((int)c).ToString("X4"));
                    else json.Append(c);
                }
                json.Append('"');
            }
            Add("commit", fields.commit);
            Add("branch", fields.branch);
            Add("repository", fields.repository);
            Add("update_id", updateId);
            return json.Append('}').ToString();
        }

        internal static HttpRequestMessage Request(string address, string name, string token, string body)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, address + Path(name));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return request;
        }
    }

    internal sealed class ReleaseBuild : IPostprocessBuildWithReport
    {
        public int callbackOrder => 1001;

        public void OnPostprocessBuild(BuildReport report)
        {
            try
            {
                var summary = report.summary;
                if (summary.result == BuildResult.Failed || summary.result == BuildResult.Cancelled) return;
                Run(summary.platform, (summary.options & BuildOptions.Development) != 0, PlayerSettings.bundleVersion,
                    () => PlayerSettings.Android.bundleVersionCode, () => PlayerSettings.iOS.buildNumber,
                    () => PlayerSettings.tvOS.buildNumber, () => PlayerSettings.macOS.buildNumber,
                    Directory.GetParent(UnityEngine.Application.dataPath).FullName, Environment.GetEnvironmentVariable,
                    (line, warning) =>
                    {
                        if (warning) Debug.LogWarning(line);
                        else Debug.Log(line);
                    });
            }
            catch (Exception)
            {
                Debug.LogWarning("duckpanel: release not registered");
            }
        }

        static string Git(string folder, string args, Stopwatch timer)
        {
            try
            {
                int Remaining() => (int)Math.Max(0, 3000 - timer.ElapsedMilliseconds);
                if (Remaining() == 0) return null;
                var start = new ProcessStartInfo("git", args)
                {
                    WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.Environment.Remove("GIT_DIR");
                start.Environment.Remove("GIT_WORK_TREE");
                start.Environment["GIT_TERMINAL_PROMPT"] = "0";
                start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
                using var process = Process.Start(start);
                var output = process.StandardOutput.ReadToEndAsync();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(Remaining()))
                {
                    process.Kill();
                    return null;
                }
                return process.ExitCode == 0 && output.Wait(Remaining()) ? output.Result.Trim() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static void Run(BuildTarget target, bool development, string version, Func<int> android,
            Func<string> ios, Func<string> tvos, Func<string> macos, string project, Func<string, string> env,
            Action<string, bool> logger, int timeoutMs = 10000)
        {
            if (development) return;
            string token = null, name = null;
            void Log(string message, bool warning = false)
            {
                var line = "duckpanel: " + message;
                if (!string.IsNullOrEmpty(token)) line = line.Replace(token, "[redacted]");
                logger(line.Replace('\r', ' ').Replace('\n', ' '), warning);
            }

            try
            {
                token = env("DUCKPANEL_UPLOAD_TOKEN");
                name = env("DUCKPANEL_RELEASE");
                if (string.IsNullOrEmpty(name))
                {
                    if (string.IsNullOrEmpty(version)) return;
                    name = ReleaseStamp.Text(target, version, android, ios, tvos, macos) ?? version;
                }
                if (!ReleaseRegister.Registers(name))
                {
                    Log("release name exceeds 200 characters", true);
                    return;
                }
                if (string.IsNullOrWhiteSpace(token))
                {
                    Log("no DUCKPANEL_UPLOAD_TOKEN; release not registered");
                    return;
                }
                var url = env("DUCKPANEL_URL");
                var address = ReleaseRegister.Base(string.IsNullOrEmpty(url) ? "https://ingest.duckpanel.io" : url);
                if (address == null)
                {
                    Log("invalid DUCKPANEL_URL; release not registered", true);
                    return;
                }

                var timer = Stopwatch.StartNew();
                string Lookup(string args) => Git(project, args, timer);
                bool tracked = Lookup("rev-parse HEAD:./") != null;
                var fields = ReleaseRegister.Sources(default, tracked, tracked
                    ? (Lookup("rev-parse HEAD"), Lookup("branch --show-current"),
                        Lookup("remote get-url origin")) : default, env);
                using var request = ReleaseRegister.Request(address, name, token, ReleaseRegister.Body(fields, null));
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                {
                    Timeout = TimeSpan.FromMilliseconds(timeoutMs)
                };
                using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                    .GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) Log($"release {name} registered");
                else Log($"release {name} not registered (HTTP {(int)response.StatusCode})", true);
            }
            catch (Exception)
            {
                Log($"release {name} not registered (no answer)", true);
            }
        }
    }
}
