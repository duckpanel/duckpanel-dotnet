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
}
