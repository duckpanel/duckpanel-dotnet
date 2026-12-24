using System.IO.Compression;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private readonly List<ScreenshotRequest> shots = new();

    private void Screenshots(bool complete = true)
    {
        options.AttachScreenshot = true;
        options.MonotonicClock = () => elapsed;
        options.ScreenshotSource = request =>
        {
            shots.Add(request);
            if (complete) request.Complete(new byte[42], "image/jpeg");
        };
    }

    private static void Error(DuckpanelClient client, string message = "oops") =>
        client.CaptureLog("Failure", message, new(), false);

    private bool[] Pictures() => Events().Select(e => Props(e).TryGetProperty("$attachments", out _)).ToArray();

    [Fact]
    public async Task ScreenshotsDefaultOff()
    {
        options.ScreenshotSource = shots.Add;
        await using var client = Open();
        Error(client);
        await client.FlushAsync();
        Assert.Empty(shots);
        Assert.False(Assert.Single(Pictures()));
    }

    [Fact]
    public async Task MissingSourceWarnsOnce()
    {
        options.AttachScreenshot = true;
        await using var client = Open();
        Error(client);
        await client.FlushAsync();
        Assert.Equal("duckpanel: screenshots are not available here", Assert.Single(warnings));
        Assert.False(Assert.Single(Pictures()));
    }

    [Fact]
    public async Task OnlyUnhandledNonfatalExceptionsByDefault()
    {
        Screenshots();
        options.BeforeSend = p =>
        {
            if (Equals(p["$error_message"], "hang")) p["$mechanism"] = "hang";
            return p;
        };
        await using var client = Open();
        client.CaptureError(new Exception());
        client.CaptureUnhandled(new Exception(), true);
        Error(client, "hang");
        elapsed = double.NaN;
        Error(client);
        elapsed = 0;
        Error(client);
        await client.FlushAsync();
        Assert.True(Assert.Single(shots).Mask);
        Assert.Equal(new[] { false, false, false, false, true }, Pictures());
        var entry = Assert.Single(Props(Events().Last()).GetProperty("$attachments").EnumerateArray());
        Assert.Equal(3, entry.EnumerateObject().Count());
        Assert.Equal(4, entry.GetProperty("id").GetGuid().Version);
        Assert.Equal("screenshot", entry.GetProperty("kind").GetString());
        Assert.Equal(42, entry.GetProperty("bytes").GetInt32());
    }

    [Fact]
    public async Task CallbackSeesEditedReport()
    {
        Screenshots();
        options.AttachOn = AttachOn.All;
        options.Mask = false;
        options.BeforeSend = p =>
        {
            p["$handled"] = true;
            p["$fatal"] = false;
            p["$error_type"] = "Edited";
            return p;
        };
        AttachmentInfo? seen = null;
        options.BeforeAttachment = info => { seen = info; return true; };
        await using var client = Open();
        client.CaptureUnhandled(new Exception(), true);
        await client.FlushAsync();
        Assert.False(Assert.Single(shots).Mask);
        Assert.True(Assert.Single(Pictures()));
        Assert.NotNull(seen);
        Assert.Equal("screenshot", seen.Kind);
        Assert.Null(seen.ScreenName);
        Assert.Equal("Edited", seen.ErrorType);
        Assert.True(seen.Handled);
        Assert.False(seen.Fatal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Checkout", false)]
    [InlineData("checkout", true)]
    [InlineData("Checkout2", true)]
    [InlineData("/settings/profile", false)]
    [InlineData("/settings/a/b", false)]
    [InlineData("/settings/", false)]
    [InlineData("/settings", true)]
    [InlineData("Home", true)]
    [InlineData("a.b/c", false)]
    [InlineData("axb/c", true)]
    public async Task ScreenExclusions(string? screen, bool allowed)
    {
        Screenshots();
        options.NoScreenshotOn = new List<string> { "Checkout", "/settings/*", "a.*/c", null! };
        await using var client = Open();
        options.NoScreenshotOn.Clear();
        if (screen != null) client.Screen(screen);
        Error(client);
        await client.FlushAsync();
        Assert.Equal(allowed, Assert.Single(Pictures()));
        Assert.Equal(allowed ? 1 : 0, shots.Count);
    }

    [Fact]
    public async Task MarkerAndVetoPrecedeCaptureAndRateLimit()
    {
        Screenshots();
        options.NoScreenshotOn = new List<string>();
        bool marked = true;
        options.NoCaptureShown = () => marked;
        int calls = 0;
        options.BeforeAttachment = _ => ++calls switch { 1 => false, 2 => throw new Exception(), _ => true };
        await using var client = Open();
        Error(client);
        marked = false;
        Error(client);
        Error(client);
        Assert.Empty(shots);
        Error(client);
        Error(client);
        elapsed = 1999;
        Error(client, "again");
        elapsed = 2000;
        Error(client, "again");
        await client.FlushAsync();
        Assert.Equal(2, shots.Count);
        Assert.Equal("duckpanel: before_attachment threw", Assert.Single(warnings));
        Assert.Equal(new[] { false, false, false, true, false, false, true }, Pictures());
    }

    [Theory]
    [InlineData(409600, 204800, 204800)]
    [InlineData(409600, 358400, null)]
    [InlineData(307200, 0, 307200)]
    public void FitsPictureOnce(int initial, int retry, int? expected)
    {
        var steps = new List<int>();
        var bytes = DuckpanelClient.FitScreenshot(step =>
        {
            steps.Add(step);
            return new byte[step == 0 ? initial : retry];
        });
        Assert.Equal(expected, bytes?.Length);
        Assert.Equal(initial > 307200 ? new[] { 0, 1 } : new[] { 0 }, steps);
    }

    [Theory]
    [InlineData(10, 42)]
    [InlineData(1, 5242880)]
    public async Task LimitsHeldPictures(int count, int size)
    {
        Screenshots(false);
        var release = new TaskCompletionSource<int>();
        respond = () => release.Task;
        await using var client = Open();
        try
        {
            for (int i = 0; i <= count; i++)
            {
                elapsed += 2000;
                Error(client, i.ToString());
                shots.Last().Complete(new byte[size], "image/jpeg");
            }
        }
        finally { release.SetResult(204); }
        await client.FlushAsync();
        Assert.Equal(count, Pictures().Count(x => x));
        Assert.Equal(count + 1, Pictures().Length);
        if (count == 10) Assert.Equal(count, shots.Count);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("null")]
    [InlineData("deadline")]
    [InlineData("flush")]
    [InlineData("save")]
    [InlineData("dispose")]
    [InlineData("reset")]
    [InlineData("optout")]
    public async Task WaitingReportFinishesOnce(string action)
    {
        Screenshots(false);
        await using var client = Open();
        var id = client.DistinctId;
        Error(client);
        var request = Assert.Single(shots);
        Assert.Empty(Events());
        switch (action)
        {
            case "complete": request.Complete(new byte[1], "image/jpeg"); break;
            case "null": request.Complete(null, null); break;
            case "deadline": await Next(); break;
            case "flush": await client.FlushAsync(); break;
            case "save": client.SaveAndFlush(); break;
            case "dispose": await client.DisposeAsync(); break;
            case "reset": client.Reset(); break;
            case "optout": client.OptOut(); client.OptIn(); break;
        }
        request.Complete(new byte[2], "image/jpeg");
        await client.FlushAsync();
        if (action == "optout") Assert.Empty(Events());
        else
        {
            Assert.Equal(action == "complete", Assert.Single(Pictures()));
            Assert.Equal(id, Assert.Single(Events()).GetProperty("distinct_id").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogIsReadyBeforeCaptureAndListedSecond(bool mask)
    {
        Screenshots(false);
        if (!mask) options.Mask = false;
        options.AttachLogs = true;
        var release = new TaskCompletionSource<int>();
        respond = () => release.Task;
        await using var client = Open();
        try
        {
            Assert.False(client.HasOptedOut());
            client.RecordLog("first\r\nsecond\n");
            Error(client);
            var request = Assert.Single(shots);
            Assert.Equal(mask, request.Mask);
            var log = Assert.Single(client.Held);
            Assert.Equal("text/plain", log.Value.Type);
            using var gzip = new GZipStream(new MemoryStream(log.Value.Bytes), CompressionMode.Decompress);
            Assert.Equal("first\nsecond", await new StreamReader(gzip).ReadToEndAsync());
            request.Complete(new byte[1], "image/jpeg");
            await Next();
            var entries = Props(Assert.Single(Events())).GetProperty("$attachments");
            Assert.Equal("screenshot", entries[0].GetProperty("kind").GetString());
            Assert.Equal("log", entries[1].GetProperty("kind").GetString());
            Assert.Equal(log.Key, entries[1].GetProperty("id").GetString());
            Assert.Equal(log.Value.Bytes.Length, entries[1].GetProperty("bytes").GetInt32());
        }
        finally { release.SetResult(204); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LogsFollowExceptionEligibilityOnly(bool enabled, bool all)
    {
        Screenshots();
        options.NoScreenshotOn = ["*"];
        options.NoCaptureShown = () => true;
        if (enabled) options.AttachLogs = true;
        if (all) options.AttachOn = AttachOn.All;
        options.BeforeSend = p =>
        {
            if (Equals(p["$error_message"], "hang")) p["$mechanism"] = "hang";
            return p;
        };
        await using var client = Open();
        Assert.False(client.HasOptedOut());
        client.RecordLog("line");
        if (!enabled) Assert.Empty(client.LogRing);
        client.CaptureError(new Exception());
        client.CaptureUnhandled(new Exception(), true);
        Error(client, "hang");
        for (int i = 0; i < 3; i++) Error(client);
        await client.FlushAsync();
        Assert.Empty(shots);
        Assert.Equal(new[] { all, enabled, false, enabled, enabled, enabled }, Pictures());
    }

    [Fact]
    public async Task LogCallbackGetsCappedCopyAndEditsAreCappedAgain()
    {
        options.AttachLogs = true;
        var seen = new List<string[]>();
        options.BeforeAttachment = info =>
        {
            seen.Add(info.Lines!.ToArray());
            switch (seen.Count)
            {
                case 1: info.Lines![0] = "edited"; break;
                case 2: info.Lines = Enumerable.Repeat(new string('x', 3000), 501).ToList(); break;
                case 3: info.Lines = null; break;
                case 4: throw new Exception();
                default: return false;
            }
            return true;
        };
        var release = new TaskCompletionSource<int>();
        respond = () => release.Task;
        await using var client = Open();
        try
        {
            Assert.False(client.HasOptedOut());
            for (int i = 1; i <= 599; i++) client.RecordLog($"L{i}");
            client.RecordLog(new string('é', 3000));
            Error(client);
            Error(client);
            for (int i = 0; i < 500; i++) client.RecordLog(i.ToString().PadLeft(2048));
            Error(client);
            Error(client);
            Error(client);
            Assert.Equal(Enumerable.Range(101, 499).Select(i => $"L{i}").Append(new string('é', 1024)), seen[0]);
            Assert.Equal(seen[0], seen[1]);
            Assert.Equal(Enumerable.Range(373, 127).Select(i => i.ToString().PadLeft(2048)), seen[2]);
            var logs = client.Held.Values.Select(a =>
            {
                using var gzip = new GZipStream(new MemoryStream(a.Bytes), CompressionMode.Decompress);
                return new StreamReader(gzip).ReadToEnd();
            }).ToArray();
            Assert.Contains("edited\nL102", logs[0]);
            Assert.Equal(string.Join("\n", Enumerable.Repeat(new string('x', 2048), 127)), logs[1]);
        }
        finally { release.SetResult(204); }
        await client.FlushAsync();
        Assert.Equal(new[] { true, true, false, false, false }, Pictures());
        Assert.Contains("duckpanel: before_attachment threw", warnings);
    }

    [Fact]
    public async Task ScreenshotReservesLastSlotAfterNineVetoes()
    {
        Screenshots();
        options.AttachLogs = true;
        int attempts = 0;
        options.BeforeAttachment = info => info.Kind == "log" || ++attempts == 10;
        var release = new TaskCompletionSource<int>();
        respond = () => release.Task;
        await using var client = Open();
        try
        {
            Assert.False(client.HasOptedOut());
            client.RecordLog("line");
            for (int i = 0; i < 10; i++) Error(client, i.ToString());
            Assert.Single(shots);
            Assert.Equal(10, client.Held.Count);
        }
        finally { release.SetResult(204); }
        await client.FlushAsync();
        Assert.Equal(Enumerable.Repeat("log", 9).Append("screenshot"), Events().Select(e =>
            Assert.Single(Props(e).GetProperty("$attachments").EnumerateArray()).GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task LogRingRespectsConsentAndResetAcrossThreads()
    {
        options.AttachLogs = true;
        await using var client = Open();
        Assert.False(client.HasOptedOut());
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            for (int j = 0; j < 1000; j++) client.RecordLog($"{i}-{j}");
        })));
        Assert.Equal(500, client.LogRing.Distinct().Count());
        client.OptOut();
        client.RecordLog("private");
        client.OptIn();
        Assert.Empty(client.LogRing);
        client.RecordLog("new");
        Assert.Equal("new", Assert.Single(client.LogRing));
        client.Reset();
        Assert.Empty(client.LogRing);
    }

    private Func<string>? answer;
    private Func<CancellationToken, Task<int>> uploadStatus = _ => Task.FromResult(200);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Method, string Url, string Auth,
        string? Type, string Encoding, byte[] Body, long At)> uploads = new();

    private string AttachmentId(int index = 0) =>
        Props(Events().First()).GetProperty("$attachments")[index].GetProperty("id").GetString()!;

    private void RequestAttachment(int index = 0, string token = "ticket")
    {
        Screenshots();
        respond = () => Task.FromResult(200);
        answer = () => System.Text.Json.JsonSerializer.Serialize(new { attachments = new[] { new { id = AttachmentId(index), token } } });
    }

    private static async Task AwaitDeletion(DuckpanelClient client)
    {
        for (int i = 0; i < 300; i++)
        {
            await client.FlushAsync();
            if (client.Held.Count == 0) return;
            await Task.Delay(10);
        }
        Assert.Empty(client.Held);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UploadOnlyRequestedAttachment(int index)
    {
        RequestAttachment(index);
        options.AttachLogs = true;
        await using var client = Open();
        Assert.False(client.HasOptedOut());
        client.RecordLog("line");
        Error(client);
        await AwaitDeletion(client);
        var put = Assert.Single(uploads);
        Assert.Equal("PUT", put.Method);
        Assert.Equal($"/v1/attachments/{AttachmentId(index)}?key=a%2Bb", put.Url);
        Assert.Equal("Bearer ticket", put.Auth);
        Assert.Empty(put.Encoding);
        Assert.Equal(index == 0 ? "image/jpeg" : "text/plain", put.Type);
        if (index == 0) Assert.Equal(new byte[42], put.Body);
        else
        {
            using var gzip = new GZipStream(new MemoryStream(put.Body), CompressionMode.Decompress);
            Assert.Equal("line", await new StreamReader(gzip).ReadToEndAsync());
        }
    }

    [Theory]
    [InlineData(400, "ticket")]
    [InlineData(200, null)]
    [InlineData(200, "")]
    [InlineData(200, "bad\ntoken")]
    public async Task UploadRequiresSuccessfulBatchAndToken(int status, string? token)
    {
        RequestAttachment(token: token ?? "");
        if (token == null) answer = () => "{}";
        respond = () => Task.FromResult(status);
        await using var client = Open();
        Error(client);
        await client.FlushAsync();
        Assert.Empty(client.Held);
        Assert.Empty(uploads);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("oversized")]
    public async Task UploadRejectsInvalidAnswer(string body)
    {
        RequestAttachment();
        var valid = answer!;
        answer = () => body == "oversized" ? valid().PadRight(65537) : body;
        await using var client = Open();
        Error(client);
        await client.FlushAsync();
        Assert.Empty(client.Held);
        Assert.Empty(uploads);
    }

    [Theory]
    [InlineData(409, 1)]
    [InlineData(400, 1)]
    [InlineData(200, 2)]
    [InlineData(503, 5)]
    public async Task UploadAttempts(int status, int count)
    {
        RequestAttachment();
        var last = new TaskCompletionSource();
        uploadStatus = _ =>
        {
            if (uploads.Count == count) last.TrySetResult();
            return Task.FromResult(status == 200 && uploads.Count == 1 ? 503 : status);
        };
        await using var client = Open();
        if (count == 5) client.UploadDelay = _ => 1;
        Error(client);
        await client.FlushAsync();
        await last.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await AwaitDeletion(client);
        Assert.Equal(count, uploads.Count);
        if (count == 2) Assert.True(uploads.Last().At - uploads.First().At >= 790);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadCancelledOnConsentChangeOrReset(bool reset)
    {
        RequestAttachment();
        var started = new TaskCompletionSource();
        var aborted = new TaskCompletionSource();
        uploadStatus = async token =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { aborted.SetResult(); }
            return 503;
        };
        await using var client = Open();
        Error(client);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (reset) client.Reset(); else client.OptOut();
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(client.Held);
        Assert.Single(uploads);
    }

    [Fact]
    public async Task UploadDeletedOnBatchEviction()
    {
        Screenshots();
        options.MaxQueuedEvents = 100;
        var release = new TaskCompletionSource<int>();
        respond = () => release.Task;
        await using var client = Open();
        try
        {
            Error(client);
            await Next();
            Assert.Single(client.Held);
            for (int i = 0; i < 100; i++) client.Track("event");
            Assert.Empty(client.Held);
        }
        finally { release.SetResult(204); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadExpiresOrIsLostOnRestart(bool expire)
    {
        Screenshots();
        respond = () => Task.FromResult(503);
        await using (var client = Open())
        {
            Error(client);
            await client.FlushAsync();
            Assert.Single(client.Held);
            if (expire)
            {
                long future = 86400000 + client.Held.Values.Single().Captured;
                client.AttachmentNow = () => future;
                await client.FlushAsync();
                Assert.Empty(client.Held);
            }
        }
        RequestAttachment();
        await using var restarted = Open();
        await restarted.FlushAsync();
        Assert.Empty(restarted.Held);
        Assert.Empty(uploads);
    }
}
