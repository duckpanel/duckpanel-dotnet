using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
    private readonly Action<ScreenshotRequest>? screenshotSource;
    private readonly Func<bool>? noCaptureShown;
    private readonly Func<AttachmentInfo, bool>? beforeAttachment;
    private readonly AttachOn attachOn;
    private readonly bool mask;
    private readonly string[] excludedScreens;
    private double lastAttempt = double.NegativeInfinity;
    private readonly Dictionary<ScreenshotRequest, (JsonValue Item, long Deadline)> waiting = new();
    private readonly Dictionary<string, (byte[] Bytes, string Type, long Captured)> held = new();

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

    private void SubmitReport(JsonValue item)
    {
        var props = ReportProps(item);
        props.Remove("$attachments");
        if (screenshotSource != null && props.GetValueOrDefault("$mechanism") is "exception"
            && props.GetValueOrDefault("$fatal") is not true
            && (props.GetValueOrDefault("$handled") is false || attachOn == AttachOn.All))
        {
            double now = MonotonicNow();
            if (now - lastAttempt >= 2000 && ScreenAllowed() && held.Count + waiting.Count < 10
                && Keep(new AttachmentInfo("screenshot", props)))
            {
                lastAttempt = now;
                var request = new ScreenshotRequest(mask, FinishScreenshot);
                waiting.Add(request, (item, clock.ElapsedMilliseconds + 1000));
                try { screenshotSource(request); }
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
        if (now < report.Deadline && bytes != null && type != null
            && bytes.Length <= 5242880 - held.Values.Sum(a => a.Bytes.Length))
        {
            var id = Guid.NewGuid().ToString();
            var props = ReportProps(report.Item);
            props["$attachments"] = new[] { new { id, kind = "screenshot", bytes = bytes.Length } };
            if (Size(props) <= Budget) held.Add(id, (bytes, type, now));
            else props.Remove("$attachments");
        }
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
        Enqueue(item);
        Build();
    }
}
