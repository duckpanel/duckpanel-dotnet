using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;

namespace Duckpanel;

/// <summary>Errors eligible for attachments.</summary>
public enum AttachOn { Unhandled, All }

/// <summary>Details supplied before capturing an attachment.</summary>
public sealed class AttachmentInfo
{
    internal AttachmentInfo(string kind, JsonObject props)
    {
        Kind = kind;
        ScreenName = props.GetValueOrDefault("$screen_name") as string;
        ErrorType = props.GetValueOrDefault("$error_type") as string ?? "";
        Handled = props.GetValueOrDefault("$handled") is true;
        Fatal = props.GetValueOrDefault("$fatal") is true;
    }

    /// <summary>Either screenshot or log.</summary>
    public string Kind { get; }
    /// <summary>The reported screen, if known.</summary>
    public string? ScreenName { get; }
    /// <summary>The reported error type.</summary>
    public string ErrorType { get; }
    /// <summary>Whether the reported error was handled.</summary>
    public bool Handled { get; }
    /// <summary>Whether the reported error was fatal.</summary>
    public bool Fatal { get; }
    /// <summary>Editable lines for a log attachment only.</summary>
    public IList<string>? Lines { get; set; }
}

internal sealed class ScreenshotRequest
{
    internal bool Mask { get; }
    private Action<ScreenshotRequest, byte[]?, string?>? finish;

    internal ScreenshotRequest(bool mask, Action<ScreenshotRequest, byte[]?, string?> finish)
    {
        Mask = mask;
        this.finish = finish;
    }

    internal void Complete(byte[]? bytes, string? contentType = null) =>
        Interlocked.Exchange(ref finish, null)?.Invoke(this, bytes, contentType);
}

public sealed partial class DuckpanelClient
{
    internal Func<int, long>? UploadDelay { get; set; }
    internal Func<long>? AttachmentNow { get; set; }
    private readonly Action<ScreenshotRequest>? screenshotSource;
    private readonly Func<bool>? noCaptureShown;
    private readonly Func<AttachmentInfo, bool>? beforeAttachment;
    private readonly AttachOn attachOn;
    private readonly bool mask;
    private readonly string[] excludedScreens;
    private double lastAttempt = double.NegativeInfinity;
    private readonly Dictionary<ScreenshotRequest, (JsonValue Item, long Deadline)> waiting = new();
    private readonly Dictionary<string, Attachment> held = new();

    internal sealed class Attachment
    {
        internal byte[] Bytes = null!;
        internal string Type = null!;
        internal long Captured, Due;
        internal int Attempts;
        internal string? Token;
    }

    private long Now => AttachmentNow?.Invoke() ?? clock.ElapsedMilliseconds;
    private CancellationTokenSource? uploading;
    private string? uploadingId;

    private void ClearAttachments()
    {
        held.Clear();
        uploading?.Cancel();
    }

    private void Answer(Batch batch, string? answer)
    {
        if (answer != null)
        {
            try
            {
                if (Json.Read(answer) is JsonObject obj && obj.GetValueOrDefault("attachments") is List<object?> entries)
                    foreach (var entry in entries.OfType<JsonObject>())
                        if (entry.GetValueOrDefault("id") is string id && batch.Attachments.Contains(id)
                            && held.TryGetValue(id, out var file)
                            && entry.GetValueOrDefault("token") is string { Length: > 0 } token && !token.Any(char.IsControl))
                            file.Token = token;
            }
            catch (FormatException) { }
        }
        foreach (var id in batch.Attachments)
            if (held.TryGetValue(id, out var file) && file.Token == null) held.Remove(id);
    }

    private long CheckUploads()
    {
        long next = long.MaxValue;
        if (held.Count == 0 || optedOut || closed) return next;
        long now = Now;
        foreach (var pair in held.ToArray())
        {
            var file = pair.Value;
            long expires = file.Captured + 86400000;
            if (expires <= now)
            {
                held.Remove(pair.Key);
                if (uploadingId == pair.Key) uploading?.Cancel();
                continue;
            }
            next = Math.Min(next, expires);
            if (uploading != null || file.Token == null) continue;
            if (file.Due > now) next = Math.Min(next, file.Due);
            else
            {
                uploading = new CancellationTokenSource();
                uploadingId = pair.Key;
                _ = UploadAsync(pair.Key, file, uploading.Token);
            }
        }
        return next;
    }

    private async Task UploadAsync(string id, Attachment file, CancellationToken cancel)
    {
        int status = await transport.UploadAsync(id, file.Token!, file.Type, file.Bytes, cancel).ConfigureAwait(false);
        Post(() =>
        {
            uploading!.Dispose();
            uploading = null;
            uploadingId = null;
            if (!held.ContainsKey(id)) return;
            if (!Retry(status) || ++file.Attempts >= 5) held.Remove(id);
            else file.Due = Now + (UploadDelay?.Invoke(file.Attempts - 1) ?? RetryDelay(file.Attempts - 1));
        });
    }

    internal static byte[]? FitScreenshot(Func<int, byte[]?> encode)
    {
        var bytes = encode(0);
        if (bytes?.Length > 307200) bytes = encode(1);
        return bytes?.Length <= 307200 ? bytes : null;
    }

    private static bool Matches(string pattern, string name)
    {
        int p = 0, n = 0, star = -1, retry = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; retry = n; }
            else if (p < pattern.Length && pattern[p] == name[n]) { p++; n++; }
            else if (star >= 0) { p = star + 1; n = ++retry; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private bool Keep(AttachmentInfo info)
    {
        try { return beforeAttachment?.Invoke(info) ?? true; }
        catch (Exception) { Warn("duckpanel: before_attachment threw"); return false; }
    }

    private static JsonObject ReportProps(JsonValue item) => (JsonObject)((JsonObject)item.Data!)["props"]!;

    internal IReadOnlyDictionary<string, Attachment> Held => held;
    private readonly bool attachLogs;
    internal bool LogsEnabled => attachLogs;
    private readonly Queue<string> logRing = new();
    internal List<string> LogRing { get { lock (logRing) return logRing.ToList(); } }

    internal void RecordLog(string text)
    {
        if (!attachLogs || !ready.Task.IsCompleted || optedOut) return;
        lock (logRing)
        {
            if (optedOut) return;
            var lines = text.Replace("\r\n", "\n").Split('\n');
            int count = lines.Length - (text.EndsWith("\n", StringComparison.Ordinal) ? 1 : 0);
            for (int i = Math.Max(0, count - 500); i < count; i++)
            {
                if (logRing.Count == 500) logRing.Dequeue();
                logRing.Enqueue(Cut(lines[i], 2048));
            }
        }
    }

    private static List<string> CapLog(IList<string> lines)
    {
        var result = new List<string>();
        int remaining = 262144;
        for (int i = lines.Count - 1; i >= 0 && result.Count < 500; i--)
        {
            var line = Cut(lines[i], 2048);
            remaining -= Encoding.UTF8.GetByteCount(line);
            if (remaining < 0) break;
            result.Add(line);
            remaining--;
        }
        result.Reverse();
        return result;
    }

    private void AttachLog(JsonObject props)
    {
        var lines = CapLog(LogRing);
        if (lines.Count == 0) return;
        var info = new AttachmentInfo("log", props) { Lines = lines };
        if (!Keep(info) || info.Lines == null) return;
        try
        {
            lines = CapLog(info.Lines);
            if (lines.Count == 0) return;
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines));
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
                gzip.Write(bytes, 0, bytes.Length);
            Hold(props, "log", output.ToArray(), "text/plain");
        }
        catch (Exception) { Warn("duckpanel: cannot attach log"); }
    }

    private void Hold(JsonObject props, string kind, byte[] bytes, string type)
    {
        if (bytes.Length > 5242880 - held.Values.Sum(a => a.Bytes.Length)) return;
        var id = Guid.NewGuid().ToString();
        held.Add(id, new Attachment { Bytes = bytes, Type = type, Captured = Now });
        if (props.GetValueOrDefault("$attachments") is not List<object?> entries)
            props["$attachments"] = entries = new();
        entries.Insert(0, new JsonObject { ["id"] = id, ["kind"] = kind, ["bytes"] = bytes.Length });
    }

    private void SubmitReport(JsonValue item)
    {
        var props = ReportProps(item);
        props.Remove("$attachments");
        bool fatal = props.GetValueOrDefault("$fatal") is true;
        if (props.GetValueOrDefault("$mechanism") is "exception"
            && (fatal || props.GetValueOrDefault("$handled") is false || attachOn == AttachOn.All))
        {
            double now = screenshotSource != null && !fatal ? MonotonicNow() : double.NaN;
            bool capture = now - lastAttempt >= 2000 && ScreenAllowed() && held.Count + waiting.Count < 10
                && Keep(new AttachmentInfo("screenshot", props));
            if (attachLogs && held.Count + waiting.Count + (capture ? 1 : 0) < 10) AttachLog(props);
            if (capture)
            {
                lastAttempt = now;
                var request = new ScreenshotRequest(mask, FinishScreenshot);
                waiting.Add(request, (item, clock.ElapsedMilliseconds + 1000));
                try { screenshotSource!(request); }
                catch (Exception) { request.Complete(null); }
                return;
            }
        }
        SendReport(item);
    }

    private bool ScreenAllowed()
    {
        if (excludedScreens.Length != 0 && (screenName == null || excludedScreens.Any(p => Matches(p, screenName))))
            return false;
        try { return noCaptureShown?.Invoke() != true; }
        catch (Exception) { return false; }
    }

    private void FinishScreenshot(ScreenshotRequest request, byte[]? bytes, string? type)
    {
        if (Thread.CurrentThread != owner)
        {
            Post(() => FinishScreenshot(request, bytes, type));
            return;
        }
        if (!waiting.Remove(request, out var report)) return;
        long now = clock.ElapsedMilliseconds;
        if (now < report.Deadline && bytes != null && type != null)
            Hold(ReportProps(report.Item), "screenshot", bytes, type);
        SendReport(report.Item);
    }

    private long ReleaseReports(bool expiredOnly = false)
    {
        long next = long.MaxValue;
        if (waiting.Count == 0) return next;
        foreach (var pair in waiting.ToArray())
        {
            if (expiredOnly && pair.Value.Deadline > clock.ElapsedMilliseconds)
                next = Math.Min(next, pair.Value.Deadline);
            else
            {
                waiting.Remove(pair.Key);
                SendReport(pair.Value.Item);
            }
        }
        return next;
    }

    private void SendReport(JsonValue item)
    {
        var props = ReportProps(item);
        if (props.GetValueOrDefault("$attachments") is List<object?> entries && Size(props) > Budget)
        {
            foreach (var entry in entries.Cast<JsonObject>()) held.Remove((string)entry["id"]!);
            props.Remove("$attachments");
        }
        Enqueue(item);
        Build();
    }
}
