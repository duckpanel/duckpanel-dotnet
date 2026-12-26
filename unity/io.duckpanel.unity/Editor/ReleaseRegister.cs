using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace Duckpanel.Unity.Editor
{
    internal static class ReleaseRegister
    {
        internal static string Path(string name) => "/v1/releases/" + Uri.EscapeDataString(name);

        static bool Fits(string value, int limit) =>
            !string.IsNullOrEmpty(value) && value.Count(c => !char.IsLowSurrogate(c)) <= limit;

        internal static bool Registers(string name) => Fits(name, 200);

        static bool Http(Uri uri) => uri.Scheme == "http" || uri.Scheme == "https";

        internal static string Base(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && Http(uri) &&
            uri.Query == "" && uri.Fragment == "" ? address.TrimEnd('/') : null;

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
            var remote = Present(options.repository) ?? git.repository;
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
            var values = new Dictionary<string, string>();
            if (Fits(fields.commit, 500)) values["commit"] = fields.commit;
            if (Fits(fields.branch, 500)) values["branch"] = fields.branch;
            if (Fits(fields.repository, 500)) values["repository"] = fields.repository;
            if (Fits(updateId, 500)) values["update_id"] = updateId;

            var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(values.GetType(), settings).WriteObject(stream, values);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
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
}
