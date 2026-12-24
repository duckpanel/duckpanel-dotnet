using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Duckpanel;

internal sealed class Transport : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Uri? url;
    private readonly TimeSpan timeout;

    internal Transport(string key, string endpoint, TimeSpan requestTimeout, Action<string> warn)
    {
        timeout = requestTimeout;
        if (string.IsNullOrWhiteSpace(key) || !Uri.TryCreate(endpoint + Wire.Path(key), UriKind.Absolute, out url))
            warn("duckpanel: a project key and HTTP endpoint are required");
    }

    internal async Task<(int Status, string? Answer)> BatchAsync(string body, bool readAnswer)
    {
        if (url == null) return default;
        try
        {
            using var cancellation = new CancellationTokenSource(timeout);
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                gzip.Write(bytes, 0, bytes.Length);
            }
            buffer.Position = 0;
            using var content = new StreamContent(buffer);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (!readAnswer || !response.IsSuccessStatusCode) return (status, null);
            try
            {
                const int limit = 65536;
                var length = response.Content.Headers.ContentLength;
                if (length > limit) return (status, null);
                using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var data = new byte[limit];
                int count = 0;
                while (count < limit)
                {
                    int n = await stream.ReadAsync(data, count, limit - count, cancellation.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    count += n;
                }
                if (count == limit && length != limit) return (status, null);
                return (status, new UTF8Encoding(false, true).GetString(data, 0, count));
            }
            catch (Exception) { return (status, null); }
        }
        catch (Exception) { return default; }
    }

    internal async Task<int> UploadAsync(string id, string token, string type, byte[] bytes, CancellationToken cancel)
    {
        if (url == null) return 0;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cancellation.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(url, "attachments/" + id + url.Query));
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token).ConfigureAwait(false);
            return (int)response.StatusCode;
        }
        catch (Exception) { return 0; }
    }

    public void Dispose() => http.Dispose();
}
