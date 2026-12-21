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

    internal async Task<bool> NeedsRetryAsync(string body)
    {
        if (url == null) return true;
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
            using var response = await http.PostAsync(url, content, cancellation.Token).ConfigureAwait(false);
            return (int)response.StatusCode is 429 or >= 500 and < 600;
        }
        catch (Exception) { return true; }
    }

    public void Dispose() => http.Dispose();
}
