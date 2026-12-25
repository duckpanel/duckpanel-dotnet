using System.Text.Json.Nodes;

namespace Duckpanel.Tests;

public sealed class PerformanceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string Path => directory.GetFiles("*.json").Single().FullName;
    private double Sample => JsonNode.Parse(File.ReadAllText(Path))!["Sample"]!.GetValue<double>();

    public void Dispose() => directory.Delete(true);

    [Theory]
    [InlineData("https://api.example.com/users/8841/orders", "api.example.com/users/*/orders")]
    [InlineData("https://API.Example.com/v1/users", "api.example.com/v1/users")]
    [InlineData("https://api.example.com:443/a", "api.example.com/a")]
    [InlineData("http://localhost:8080/items/42?x=1#f", "localhost:8080/items/*")]
    [InlineData("http://localhost:80/items", "localhost/items")]
    [InlineData("https://u:p@api.example.com/x", "api.example.com/x")]
    [InlineData("https://api.example.com/orders/3f2a9c1e-8b7d-4c6a-9e5f-1a2b3c4d5e6f", "api.example.com/orders/*")]
    [InlineData("https://api.example.com/commits/9fceb02d0ae598e95dc970b74767f19372d61af8", "api.example.com/commits/*")]
    [InlineData("https://api.example.com/files/deadbeefcafe", "api.example.com/files/deadbeefcafe")]
    [InlineData("https://api.example.com/tokens/abcDEF123456ghiJKL", "api.example.com/tokens/*")]
    [InlineData("https://api.example.com/v2/report-2024", "api.example.com/v2/report-2024")]
    [InlineData("https://api.example.com", "api.example.com/")]
    [InlineData("https://api.example.com/search?q=1", "api.example.com/search")]
    [InlineData("not a url", null)]
    [InlineData("ftp://x", null)]
    public void NamesEndpoints(string url, string? name) =>
        Assert.Equal(name, DuckpanelClient.EndpointName(url));

    [Fact]
    public async Task MeasuresDoesNotWaitForLoad()
    {
        new Storage("key", directory.FullName, Assert.Fail).Save(new DeliveryState());
        File.WriteAllText(Path, "invalid");
        using var resume = new ManualResetEventSlim();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new DuckpanelClient("key", new()
        {
            StorageDirectory = directory.FullName,
            Logger = _ => { loading.TrySetResult(); resume.Wait(); }
        });
        try
        {
            await loading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await Task.Run(() => client.Measures(PerformanceKind.Frames)).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { resume.Set(); }
    }

    [Fact]
    public async Task SwitchesDefaultOnAndAreIndependent()
    {
        var options = new DuckpanelOptions { StorageDirectory = directory.FullName };
        Assert.Equal(1, options.PerformanceSampleRate);
        await using (var client = new DuckpanelClient("key", options))
        {
            Assert.False(client.HasOptedOut());
            Assert.All(Enum.GetValues<PerformanceKind>(), kind => Assert.True(client.Measures(kind)));
        }
        options.Performance = new() { Frames = false };
        await using var second = new DuckpanelClient("key", options);
        Assert.False(second.HasOptedOut());
        foreach (var kind in Enum.GetValues<PerformanceKind>())
            Assert.Equal(kind != PerformanceKind.Frames, second.Measures(kind));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    [InlineData(1.5, true)]
    [InlineData(double.NaN, true)]
    [InlineData(double.PositiveInfinity, true)]
    [InlineData(double.NegativeInfinity, true)]
    public async Task RateOnlyControlsSampledKinds(double rate, bool included)
    {
        var warnings = new List<string>();
        await using var client = new DuckpanelClient("key", new()
        {
            StorageDirectory = directory.FullName,
            Logger = warnings.Add,
            PerformanceSampleRate = rate
        });
        Assert.False(client.HasOptedOut());
        if (rate is 0 or 1) Assert.Empty(warnings);
        else Assert.StartsWith("duckpanel: performance_sample_rate", Assert.Single(warnings));
        Assert.True(client.Measures(PerformanceKind.AppStart));
        Assert.True(client.Measures(PerformanceKind.Hangs));
        Assert.Equal(included, client.Measures(PerformanceKind.ScreenLoad));
        Assert.Equal(included, client.Measures(PerformanceKind.Frames));
        Assert.Equal(included, client.Measures(PerformanceKind.Network));
    }

    [Fact]
    public async Task SampleSurvivesConsentResetAndRestart()
    {
        var options = new DuckpanelOptions { StorageDirectory = directory.FullName };
        double draw;
        await using (var client = new DuckpanelClient("key", options))
        {
            Assert.False(client.HasOptedOut());
            draw = Sample;
            Assert.True(draw >= 0 && draw < 1);
            client.Reset();
            client.OptOut();
            Assert.All(Enum.GetValues<PerformanceKind>(), kind => Assert.False(client.Measures(kind)));
        }
        Assert.Equal(draw, Sample);
        options.PerformanceSampleRate = draw;
        await using (var second = new DuckpanelClient("key", options))
        {
            Assert.True(second.HasOptedOut());
            Assert.Equal(draw, Sample);
            second.OptIn();
            Assert.True(second.Measures(PerformanceKind.Hangs));
            Assert.False(second.Measures(PerformanceKind.Frames));
        }
        Assert.Equal(draw, Sample);
    }

    [Fact]
    public async Task LegacyStateKeepsIdentity()
    {
        new Storage("key", directory.FullName, Assert.Fail).Save(new DeliveryState { DistinctId = "existing" });
        var state = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        state.Remove("Sample");
        File.WriteAllText(Path, state.ToJsonString());
        await using var client = new DuckpanelClient("key", new() { StorageDirectory = directory.FullName });
        Assert.Equal("existing", client.DistinctId);
        Assert.True(Sample is >= 0 and < 1);
    }
}

public sealed partial class DeliveryTests
{
    private double elapsed;

    private DuckpanelClient OpenRecorder()
    {
        options.MonotonicClock = () => elapsed;
        options.UtcNow = () => DateTimeOffset.UnixEpoch;
        return Open();
    }

    [Theory]
    [InlineData("staging", "r1")]
    [InlineData("production", "r1")]
    [InlineData("production", null)]
    public async Task ReleaseFieldsOnEvents(string environment, string? release)
    {
        options.Environment = environment;
        options.Release = release;
        await using var c = OpenRecorder();
        c.Track("play");
        c.Identify("user");
        c.Time("load");
        c.TimeEnd("load");
        c.RecordAppStart(100, "cold");
        c.RecordFrame(1);
        c.RecordCall("/", "GET", 10, 200);
        c.CaptureError(new Exception("manual"));
        c.SaveAndFlush();
        await c.FlushAsync();

        var events = Events();
        foreach (var name in new[] { "play", "$identify", "$timing", "$app_start", "$frame_stats", "$network_stats", "$error" })
        {
            var props = Props(events.Single(e => e.GetProperty("event").GetString() == name));
            if (release == null) Assert.False(props.TryGetProperty("$release", out _));
            else Assert.Equal(release, props.GetProperty("$release").GetString());
            if (environment == "production" && name != "$error")
                Assert.False(props.TryGetProperty("$environment", out _));
            else Assert.Equal(environment, props.GetProperty("$environment").GetString());
        }
    }

    [Fact]
    public async Task ReleaseStopsBeforePartialUtf8Character()
    {
        var prefix = new string('a', 1023);
        options.Release = prefix + "éx";
        await using var c = OpenRecorder();
        c.Track("play");
        await c.FlushAsync();

        var sent = Props(Assert.Single(Events())).GetProperty("$release").GetString()!;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(sent) <= 1024);
        Assert.Equal(prefix, sent);
    }

    [Fact]
    public async Task CallerReleaseWins()
    {
        options.Release = "r1";
        await using var c = OpenRecorder();
        c.Track("play", new Dictionary<string, string> { ["$release"] = "caller" });
        await c.FlushAsync();
        Assert.Equal("caller", Props(Assert.Single(Events())).GetProperty("$release").GetString());
    }

    [Fact]
    public async Task AppStartIgnoresSamplingAndExcludesSuperProperties()
    {
        options.PerformanceSampleRate = 0;
        options.Screen = "800x600";
        await using var c = OpenRecorder();
        c.Register(new { plan = "pro" });
        c.Screen("Home");
        c.RecordScreenLoad(240);
        c.RecordAppStart(812, "cold");
        c.RecordAppStart(60001, "warm");
        await c.CheckDueAsync();
        Assert.Empty(warnings);
        c.RecordAppStart(-1, "cold");
        c.RecordAppStart(double.NaN, "cold");
        await c.FlushAsync();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Equal("duckpanel: invalid performance duration", w));
        var e = Assert.Single(Events());
        Assert.Equal("$app_start", e.GetProperty("event").GetString());
        Assert.NotNull(Session(e));
        Assert.Equal("cold", Props(e).GetProperty("$start_kind").GetString());
        Assert.Equal(812, Props(e).GetProperty("$duration_ms").GetInt32());
        Assert.All(Props(e).EnumerateObject(), p => Assert.Contains(p.Name, new[] {
            "$platform", "$os", "$os_version", "$app_version", "$device_model", "$session_id", "$session_start", "$start_kind", "$duration_ms" }));
    }

    [Fact]
    public async Task ZeroSampleRateSuppressesScreenLoads()
    {
        options.PerformanceSampleRate = 0;
        await using var c = OpenRecorder();
        c.Screen("Home");
        c.RecordScreenLoad(240);
        await c.FlushAsync();
        Assert.Empty(Events());
    }

    [Fact]
    public async Task ScreenLoadsNeedAScreenAndRespectTheRollingMinute()
    {
        await using var c = OpenRecorder();
        c.RecordScreenLoad(10);
        c.Screen("Home");
        c.RecordScreenLoad(60001);
        for (int i = 0; i < 61; i++) c.RecordScreenLoad(239.5);
        await c.FlushAsync();
        Assert.Empty(warnings);
        Assert.Equal(60, Events().Length);
        Assert.All(Events(), e =>
        {
            Assert.Equal("$screen_load", e.GetProperty("event").GetString());
            Assert.Equal("Home", Props(e).GetProperty("$screen_name").GetString());
            Assert.Equal(240, Props(e).GetProperty("$duration_ms").GetInt32());
        });
        elapsed += 60000;
        c.RecordScreenLoad(240);
        await c.FlushAsync();
        Assert.Equal(61, Events().Length);
    }

    [Fact]
    public async Task HangsRespectThresholdAndTenSecondLimit()
    {
        await using var c = OpenRecorder();
        c.Screen("Home");
        c.RecordHang(499);
        c.RecordHang(600);
        c.RecordHang(600);
        await c.CheckDueAsync();
        elapsed += 10000;
        c.RecordHang(700);
        await c.FlushAsync();
        Assert.Equal(new[] { 600, 700 }, Events().Select(e => Props(e).GetProperty("$duration_ms").GetInt32()));
        Assert.All(Events(), e =>
        {
            Assert.Equal("$hang", e.GetProperty("event").GetString());
            Assert.Equal("Home", Props(e).GetProperty("$screen_name").GetString());
        });
    }

    [Theory]
    [InlineData(100, 250)]
    [InlineData(double.NaN, 500)]
    public async Task InvalidThresholdWarnsAndHangOmitsUnknownScreen(double thresholdMs, int expected)
    {
        options.HangThresholdMs = thresholdMs;
        await using var c = OpenRecorder();
        Assert.Equal(expected, c.HangThreshold);
        c.RecordHang(expected - 10);
        c.RecordHang(expected + 10);
        await c.FlushAsync();
        Assert.StartsWith("duckpanel: hang_threshold_ms", Assert.Single(warnings));
        var props = Props(Assert.Single(Events()));
        Assert.Equal(expected + 10, props.GetProperty("$duration_ms").GetInt32());
        Assert.False(props.TryGetProperty("$screen_name", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConsentAndSwitchesDisableRecorders(bool optedOut)
    {
        if (!optedOut) options.Performance = new() { AppStart = false, ScreenLoad = false, Hangs = false };
        await using var c = OpenRecorder();
        if (optedOut) c.OptOut();
        c.Screen("Home");
        c.RecordAppStart(812, "cold");
        c.RecordScreenLoad(240);
        c.RecordHang(600);
        await c.FlushAsync();
        Assert.Empty(Events());
    }
}
