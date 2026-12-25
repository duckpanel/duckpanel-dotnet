using System.IO.Compression;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly ConcurrentQueue<string> warnings = new();
    private readonly ConcurrentQueue<string> bodies = new();
    private readonly SemaphoreSlim received = new(0);
    private string expectedPath = "/v1/batch";
    private readonly WebApplication server;
    private readonly DuckpanelOptions options;
    private Func<Task<int>> respond = () => Task.FromResult(204);

    public DeliveryTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        server = builder.Build();
        server.MapPost("/{**path}", async ctx =>
        {
            if (ctx.Request.Path != expectedPath) return;
            if (ctx.Request.Query["key"] != "a+b") return;
            using var gzip = new GZipStream(ctx.Request.Body, CompressionMode.Decompress);
            bodies.Enqueue(await new StreamReader(gzip).ReadToEndAsync());
            received.Release();
            ctx.Response.StatusCode = await respond();
            if (answer != null) await ctx.Response.Body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(answer()));
        });
        server.MapPut("/v1/attachments/{id}", async ctx =>
        {
            var r = ctx.Request;
            using var body = new MemoryStream();
            await r.Body.CopyToAsync(body);
            uploads.Enqueue((r.Method, r.Path + r.QueryString.Value, r.Headers.Authorization.ToString(),
                r.ContentType, r.Headers.ContentEncoding.ToString(), body.ToArray(), Environment.TickCount64));
            ctx.Response.StatusCode = await uploadStatus(ctx.RequestAborted);
        });
        options = new() { StorageDirectory = directory.FullName, Logger = warnings.Enqueue };
    }

    public async Task InitializeAsync()
    {
        await server.StartAsync();
        options.Endpoint = server.Urls.Single();
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        directory.Delete(true);
    }

    private DuckpanelClient Open() => new("a+b", options);
    private async Task Next() => Assert.True(await received.WaitAsync(TimeSpan.FromSeconds(6)));
    private static JsonElement Parse(string body) => JsonSerializer.Deserialize<JsonElement>(body);

    [Fact]
    public async Task MeasuresNamedCallsAndDropsExcludedUrls()
    {
        double ms = 0;
        options.MonotonicClock = () => ms;
        options.NetworkName = (url, method, name) => name switch
        {
            "x/rename" when method == "get" && url == "https://x/rename?q=1" => "renamed",
            "x/drop" => null,
            "x/empty" => "",
            "x/throw/*" => throw new Exception(),
            _ => name
        };
        await using var client = Open();
        client.MeasureCall(options.Endpoint + "/v1/batch?key=x", "post", 1, 500);
        client.MeasureCall("https://x/drop", "get", 1, 200);
        client.MeasureCall("https://x/empty", "get", 1, 200);
        client.MeasureCall("https://x/throw/42", "post", 1, 200);
        foreach (var status in new int?[] { null, 499, 500 })
            client.MeasureCall("https://x/rename?q=1", "get", 1, status);
        await client.CheckDueAsync();
        ms = 60000;
        await client.CheckDueAsync();
        await client.FlushAsync();

        Assert.StartsWith("duckpanel: ", Assert.Single(warnings));
        var stats = Events().ToDictionary(e => Props(e).GetProperty("$endpoint").GetString()!, Props);
        Assert.Equal(2, stats.Count);
        Assert.Equal("POST", stats["x/throw/*"].GetProperty("$method").GetString());
        Assert.Equal("GET", stats["renamed"].GetProperty("$method").GetString());
        Assert.Equal(2, stats["renamed"].GetProperty("$failed").GetInt32());
        Assert.Equal(3, stats["renamed"].GetProperty("$buckets").Deserialize<int[]>()!.Sum());
    }

    [Fact]
    public async Task TrackDropsReservedNamesAndKeepsSdkEvents()
    {
        string[] names = ["$timing", "$app_start", "$screen_load", "$web_vitals", "$hang", "$frame_stats", "$network_stats"];
        await using (var client = Open())
        {
            client.Track("$error");
            foreach (var name in names) client.Track(name);
            client.Track("valid");
            client.Identify("user");
            client.SetUserProperties(new { a = 1 });
            client.SetOnce(new { b = 2 });
            client.Increment("a");
        }

        Assert.Equal(new[] { "duckpanel: $error is reserved for error capture" }
            .Concat(names.Select(name => $"duckpanel: {name} is the SDK's own event name, ignored")), warnings);
        var batch = Parse(Assert.Single(bodies));
        Assert.Equal(8, batch.GetProperty("sdk").GetProperty("dropped").GetInt32());
        Assert.Equal(new[] { "valid", "$identify", "$set", "$set_once", "$add" },
            batch.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event").GetString()));
    }

    [Fact]
    public async Task BurstOnlySnapshotsAtBatchBoundaries()
    {
        options.FlushAt = 500;
        var gate = new TaskCompletionSource<int>();
        respond = () => gate.Task;
        await using var client = Open();
        client.SaveAndFlush();
        int start = client.FullWrites;
        try
        {
            for (int i = 1; i <= 2000; i++)
            {
                client.Track("burst");
                Assert.Equal(i / 500, client.FullWrites - start);
            }
            Assert.Equal(2000, client.JournalAppends);
        }
        finally { gate.SetResult(204); }
    }

    [Fact]
    public async Task IdleWorkerSnapshotsAndClearsJournal()
    {
        await using var client = Open();
        client.SaveAndFlush();
        int start = client.FullWrites;
        client.SetUserProperties(new { level = 1 });
        client.SetOnce(new { initial = true });
        client.Increment("visits");
        client.Track("last");
        Assert.Equal(start, client.FullWrites);
        Assert.Equal(4, client.JournalAppends);
        Assert.True(SpinWait.SpinUntil(() => client.FullWrites > start, 1000));
        var file = directory.GetFiles("*.json").Single();
        Assert.Empty(File.ReadAllText(file.FullName + ".journal"));
        Assert.Equal(4, Parse(File.ReadAllText(file.FullName)).GetProperty("Pending").GetArrayLength());
    }

    [Fact]
    public async Task StateChangesFlushAndCloseSnapshotImmediately()
    {
        await using var client = Open();
        client.SaveAndFlush();
        int writes = client.FullWrites;
        client.Identify("id");
        Assert.Equal(++writes, client.FullWrites);
        client.Register(new { level = 1 });
        Assert.Equal(++writes, client.FullWrites);
        client.Reset();
        Assert.Equal(++writes, client.FullWrites);
        client.OptOut();
        Assert.Equal(++writes, client.FullWrites);
        client.OptIn();
        Assert.Equal(++writes, client.FullWrites);
        await client.FlushAsync();
        Assert.Equal(++writes, client.FullWrites);
        await client.DisposeAsync();
        Assert.Equal(++writes, client.FullWrites);
    }

    [Fact]
    public async Task DeliveredBatchIsGoneBeforeNextAttempt()
    {
        options.FlushAt = 1;
        var gate = new TaskCompletionSource<int>();
        string? snapshot = null;
        respond = () =>
        {
            if (bodies.Count == 1) return gate.Task;
            snapshot = File.ReadAllText(directory.GetFiles("*.json").Single().FullName);
            return Task.FromResult(204);
        };
        await using (var client = Open())
        {
            client.Track("first");
            client.Track("second");
            gate.SetResult(204);
            await Next();
            await Next();
        }
        Assert.DoesNotContain("first", snapshot);
        Assert.Contains("second", snapshot);
    }

    [Fact]
    public async Task ConcurrentProducersDrainExactlyOnceOnClose()
    {
        await using (var client = Open())
        {
            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                for (int j = 0; j < 500; j++) client.Track("test", new { id = i * 500 + j });
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
        }
        Assert.Equal(80, bodies.Count);
        Assert.Equal(Enumerable.Range(0, 4000), bodies.SelectMany(b => Parse(b).GetProperty("events").EnumerateArray())
            .Select(e => e.GetProperty("props").GetProperty("id").GetInt32()).Order());
    }

    [Fact]
    public async Task SlowRequestDoesNotBlockTrackingOrAllowParallelPosts()
    {
        options.FlushAt = 1;
        var gate = new TaskCompletionSource<int>();
        respond = () => gate.Task;
        await using var client = Open();
        client.Track("first");
        await Next();
        try
        {
            await Task.Run(() => client.Track("second")).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(await received.WaitAsync(150));
        }
        finally { gate.SetResult(400); }
        await client.FlushAsync();
        await Next();
        await client.FlushAsync();
        Assert.Equal(2, bodies.Count);
    }

    [Fact]
    public async Task CloseAttemptsEachDueBatchOnceEvenWhenRetriesBecomeDue()
    {
        options.FlushAt = 1;
        respond = async () =>
        {
            if (bodies.Count == 2) await Task.Delay(1300);
            return 503;
        };
        await using (var client = Open())
        {
            client.Track("one");
            client.Track("two");
        }
        Assert.Equal(2, bodies.Count);
    }

    [Fact]
    public async Task TrackIsDurableBeforeReturning()
    {
        await using var client = Open();
        client.Track("pending");
        var saved = new Storage("a+b", directory.FullName, warnings.Enqueue).Load();
        Assert.Equal("pending", Parse(Assert.Single(saved.Pending).GetRawText()).GetProperty("event").GetString());
        Assert.Empty(bodies);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task RetryFrozenBodyAfterBackoff(int status)
    {
        options.RequestTimeout = TimeSpan.FromMilliseconds(300);
        respond = async () =>
        {
            if (bodies.Count > 1) return 200;
            if (status == 0) await Task.Delay(700);
            return status == 0 ? 200 : status;
        };
        await using var client = Open();
        client.Track("retry");
        await client.FlushAsync();
        await Next();
        Assert.False(await received.WaitAsync(500));
        await Next();
        Assert.Equal(bodies.First(), bodies.Last());
    }

    [Fact]
    public async Task RestartRetriesFailedCloseAndRecoversFromTruncation()
    {
        respond = () => Task.FromResult(500);
        await using (var client = Open()) client.Track("saved");
        await Next();
        respond = () => Task.FromResult(200);
        await using (var client = Open()) await Next();
        Assert.Equal(bodies.First(), bodies.Last());
        File.WriteAllText(directory.GetFiles("*.json").Single().FullName, "{");
        await using (var client = Open()) client.Track("fresh");
        Assert.StartsWith("duckpanel: ", Assert.Single(warnings));
        Assert.Equal(3, bodies.Count);
    }

    [Fact]
    public async Task ClampAndFlushOnInterval()
    {
        options.FlushAt = 501;
        options.FlushInterval = TimeSpan.Zero;
        options.MaxQueuedEvents = 99;
        await using var client = Open();
        for (int i = 0; i < 103; i++) client.Track(i.ToString());
        await Next();
        Assert.Equal(3, warnings.Count);
        var batch = Parse(bodies.Single());
        Assert.Equal(3, batch.GetProperty("sdk").GetProperty("dropped").GetInt32());
        Assert.Equal("3", batch.GetProperty("events")[0].GetProperty("event").GetString());
    }

    [Fact]
    public async Task EvictWholeBatchAndReportOnceEvenOnFailure()
    {
        options.FlushAt = 60;
        options.MaxQueuedEvents = 100;
        respond = () => Task.FromResult(503);
        await using var client = Open();
        for (int i = 0; i < 60; i++) client.Track("old");
        await client.FlushAsync();
        for (int i = 0; i < 61; i++) client.Track("new");
        await client.FlushAsync();
        Assert.Equal(60, Parse(bodies.ElementAt(1)).GetProperty("sdk").GetProperty("dropped").GetInt32());
        Assert.False(Parse(bodies.Last()).GetProperty("sdk").TryGetProperty("dropped", out _));
    }

    private JsonElement[] Events() => bodies.SelectMany(b => Parse(b).GetProperty("events").EnumerateArray()).ToArray();
    private static JsonElement Props(JsonElement e) => e.GetProperty("props");
    private static string? Session(JsonElement e) => Props(e).GetProperty("$session_id").GetString();

    [Fact]
    public async Task TimingUsesMonotonicTimeAndOnlyPerformanceProperties()
    {
        double ms = 0;
        var now = DateTimeOffset.UnixEpoch;
        options.UtcNow = () => now;
        options.MonotonicClock = () => ms;
        options.Platform = "linux";
        options.Screen = "800x600";
        options.Ttl = new { days = 7 };
        await using var c = Open();
        c.Register(new { plan = "pro" });
        c.Time("checkout");
        now = now.AddDays(1);
        ms += 1234;
        c.TimeEnd("checkout", new { cart = 3 });
        Assert.Equal(0, c.TrailCount);
        foreach (var key in new[] { "$x", "$name", "$duration_ms" })
        {
            c.Time("bad");
            c.TimeEnd("bad", new Dictionary<string, int> { [key] = 1 });
        }
        await c.FlushAsync();
        Assert.Equal(3, warnings.Count);
        var e = Assert.Single(Events());
        Assert.Equal("$timing", e.GetProperty("event").GetString());
        Assert.Equal(7, e.GetProperty("ttl_days").GetInt32());
        Assert.NotNull(Session(e));
        var props = Props(e);
        Assert.Equal("checkout", props.GetProperty("$name").GetString());
        Assert.Equal(1234, props.GetProperty("$duration_ms").GetInt32());
        Assert.Equal(3, props.GetProperty("cart").GetInt32());
        Assert.Equal("linux", props.GetProperty("$platform").GetString());
        foreach (var key in new[] { "plan", "$locale", "$screen", "$environment" })
            Assert.False(props.TryGetProperty(key, out _));
    }

    [Fact]
    public async Task TimingLimitsRestartsAndRounds()
    {
        double ms = 0;
        options.MonotonicClock = () => ms;
        await using var c = Open();
        c.Time("");
        c.Time(string.Concat(Enumerable.Repeat("😀", 256)));
        for (int i = 0; i < 100; i++) c.Time(i.ToString());
        c.Time("extra");
        c.TimeEnd("extra");
        Assert.Equal(4, warnings.Count);
        ms = 100;
        c.Time("0");
        ms += 0.5;
        c.TimeEnd("0");
        foreach (double duration in new[] { 2.5, 1.4, 86400000.0, 86400001.0 })
        {
            c.Time("extra");
            ms += duration;
            c.TimeEnd("extra");
        }
        await c.FlushAsync();
        Assert.Equal(6, warnings.Count);
        Assert.Equal(new[] { 1, 3, 1, 86400000 }, Events().Select(e => Props(e).GetProperty("$duration_ms").GetInt32()));
    }

    [Fact]
    public async Task TimingSurvivesResetButNotOptOut()
    {
        options.MonotonicClock = () => 0;
        await using var c = Open();
        c.Time("old");
        c.OptOut();
        c.Time("");
        c.Time("ignored");
        c.TimeEnd("missing");
        c.OptIn();
        Assert.Empty(warnings);
        c.TimeEnd("old");
        c.TimeEnd("ignored");
        c.Time("kept");
        c.Reset();
        c.TimeEnd("kept");
        await c.FlushAsync();
        Assert.Equal(2, warnings.Count);
        Assert.Equal("kept", Props(Assert.Single(Events())).GetProperty("$name").GetString());
    }

    [Fact]
    public async Task IdentityAndPropertiesSurviveLaunchUntilReset()
    {
        string anon;
        options.Platform = "linux";
        options.AppVersion = "2";
        await using (var c = Open())
        {
            anon = c.DistinctId;
            Assert.Equal('4', Guid.Parse(anon).ToString()[14]);
            c.Register(new Dictionary<string, string> { { "$platform", "wrong" }, { "team", "one" } });
            c.Track("start");
            c.Identify("");
            c.Identify("user");
            c.Identify("user");
        }
        await using (var c = Open())
        {
            Assert.Equal("user", c.DistinctId);
            c.Identify("next");
            c.SetUserProperties(new { a = 1 });
            c.SetOnce(new { a = 2 });
            c.Increment("a");
            c.Track("override", new Dictionary<string, string> { { "$platform", "other" }, { "$session_id", "custom" } });
            c.Reset();
            Assert.Equal(0, c.TrailCount);
            c.Track("end");
        }
        Assert.Single(warnings);
        var e = Events();
        Assert.Equal(8, e.Length);
        Assert.Equal(anon, e[0].GetProperty("distinct_id").GetString());
        Assert.Equal("user", e[1].GetProperty("distinct_id").GetString());
        Assert.Equal("$identify", e[2].GetProperty("event").GetString());
        Assert.Equal(anon, Props(e[2]).GetProperty("$anon_distinct_id").GetString());
        Assert.NotEqual(Session(e[1]), Session(e[2]));
        Assert.Equal("linux", Props(e[2]).GetProperty("$platform").GetString());
        Assert.Equal("2", Props(e[2]).GetProperty("$app_version").GetString());
        Assert.Equal("one", Props(e[2]).GetProperty("team").GetString());
        Assert.Equal(1, Props(e[3]).GetProperty("$set").GetProperty("a").GetInt32());
        Assert.Equal(2, Props(e[4]).GetProperty("$set_once").GetProperty("a").GetInt32());
        Assert.Equal(1, Props(e[5]).GetProperty("$add").GetProperty("a").GetInt32());
        Assert.Equal("other", Props(e[6]).GetProperty("$platform").GetString());
        Assert.Equal("custom", Session(e[6]));
        Assert.NotEqual(Session(e[5]), Session(e[7]));
        Assert.False(Props(e[7]).TryGetProperty("team", out _));
        Assert.NotEqual(anon, e[7].GetProperty("distinct_id").GetString());
    }

    [Fact]
    public async Task SessionBoundaryAndCalendarLifetime()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        options.UtcNow = () => now;
        options.Ttl = new { months = 1 };
        await using (var c = Open())
        {
            c.Track("a", ttl: new { days = 50 });
            now = now.AddMinutes(30);
            c.Track("b", ttl: new { days = 1 });
            now = now.AddMinutes(30).AddMilliseconds(1);
            c.Track("$internal", ttl: new { days = 1 });
            now = now.AddMonths(1);
            c.Identify("u");
        }
        var e = Events();
        Assert.Equal(Session(e[0]), Session(e[1]));
        Assert.NotEqual(Session(e[1]), Session(e[2]));
        Assert.Equal(new[] { 31, 1, 31, 28 }, e.Select(x => x.GetProperty("ttl_days").GetInt32()));
    }

    [Fact]
    public async Task ConsentClearsTrailAndDiscardsOutstandingWork()
    {
        options.FlushAt = 1;
        var gate = new TaskCompletionSource<int>();
        respond = () => gate.Task;
        await using (var c = Open())
        {
            try
            {
                c.Track("started");
                await Next();
                Assert.Equal(1, c.TrailCount);
                c.OptIn();
                Assert.Equal(0, c.TrailCount);
                c.Track("pending");
                c.OptOut();
                Assert.Equal(0, c.TrailCount);
                var id = c.DistinctId;
                c.Identify("ignored");
                c.Track("$error");
                Assert.Equal(id, c.DistinctId);
                c.Reset();
                Assert.NotEqual(id, c.DistinctId);
                c.OptIn();
            }
            finally { gate.SetResult(500); }
        }
        Assert.Empty(warnings);
        await using (var c = Open()) { Assert.False(c.HasOptedOut()); c.OptOut(); }
        await using (var c = Open()) { Assert.True(c.HasOptedOut()); c.OptIn(); }
        options.OptOutByDefault = true;
        await using (var c = Open()) Assert.False(c.HasOptedOut());
        Assert.Single(bodies);
    }

    [Fact]
    public async Task DefaultOutWipesSavedRetryBeforeStartup()
    {
        respond = () => Task.FromResult(500);
        await using (var c = Open()) c.Track("saved");
        options.OptOutByDefault = true;
        await using (var c = Open()) Assert.True(c.HasOptedOut());
        options.OptOutByDefault = false;
        await using (var c = Open()) Assert.False(c.HasOptedOut());
        Assert.Single(bodies);
    }

    private const string InvalidEndpoint = "duckpanel: invalid endpoint; expected an http(s) base URL without query or fragment";

    [Fact]
    public void MissingEndpointUsesHostedDefault()
    {
        Assert.Equal("https://ingest.duckpanel.io", DuckpanelClient.DefaultEndpoint);
        Assert.Equal(DuckpanelClient.DefaultEndpoint, DuckpanelClient.ResolveEndpoint(new DuckpanelOptions().Endpoint, warnings.Enqueue));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(null, "https://ingest.duckpanel.io")]
    [InlineData("", "https://ingest.duckpanel.io")]
    [InlineData("   ", "https://ingest.duckpanel.io")]
    [InlineData("https://ingest.acme.dev", "https://ingest.acme.dev")]
    [InlineData("https://ingest.acme.dev///", "https://ingest.acme.dev")]
    [InlineData("http://localhost:8090/duckpanel/", "http://localhost:8090/duckpanel")]
    [InlineData("ftp://x.example", null)]
    [InlineData("x.example", null)]
    [InlineData("https://x.example/?a=1", null)]
    [InlineData("https://x.example/#f", null)]
    [InlineData(42, null)]
    public void ResolvesEndpoint(object? value, string? expected)
    {
        Assert.Equal(expected, DuckpanelClient.ResolveEndpoint(value, warnings.Enqueue));
        if (expected == null) Assert.Equal(InvalidEndpoint, Assert.Single(warnings));
        else Assert.Empty(warnings);
    }

    [Fact]
    public async Task InvalidInitAllowsRetryAndSecondValidInitKeepsOriginalSettings()
    {
        options.Endpoint = "ftp://x";
        Assert.Null(DuckpanelClient.Init("a+b", options));
        Assert.Equal(InvalidEndpoint, Assert.Single(warnings));
        Assert.Null(DuckpanelClient.GetDefault(_ => { }));
        warnings.Clear();
        options.Endpoint = server.Urls.Single() + "/prefix/";
        expectedPath = "/prefix/v1/batch";
        await using var first = DuckpanelClient.Init("a+b", options);
        Assert.Same(first, DuckpanelClient.Init("other", new DuckpanelOptions()));
        Assert.StartsWith("duckpanel: ", Assert.Single(warnings));
        Assert.NotNull(first);
        first.Track("original");
        await first.FlushAsync();
        Assert.Single(bodies);
    }

    [Fact]
    public async Task SavedLifetimeSurvivesChangedDefault()
    {
        options.Ttl = new { days = 7 };
        respond = () => Task.FromResult(500);
        await using (var c = Open()) c.Track("saved");
        options.Ttl = new { days = 2 };
        respond = () => Task.FromResult(204);
        await using (var c = Open()) await c.FlushAsync();
        Assert.Equal(new[] { 7, 7 }, Events().Select(e => e.GetProperty("ttl_days").GetInt32()));
    }

    [Fact]
    public async Task ScreenAppearsOnReportsAndInTrail()
    {
        var seen = new List<object?>();
        options.BeforeSend = report =>
        {
            seen.Add(report["$screen_name"]);
            return report;
        };
        await using var c = Open();
        c.Track("opened");
        c.Screen("Order 8841");
        c.CaptureError(new Exception("manual"));
        c.Reset();
        c.CaptureLog("Log", "log", new(), true);
        await c.FlushAsync();
        c.OptOut();
        c.OptIn();
        c.CaptureUnhandled(new Exception("fatal"), true);
        await c.FlushAsync();

        Assert.Equal(3, seen.Count);
        Assert.All(seen, name => Assert.Equal("Order 8841", name));
        var reports = Events().Skip(1).Select(e => e.GetProperty("props")).ToArray();
        Assert.Equal(3, reports.Length);
        Assert.All(reports, report => Assert.Equal("Order 8841", report.GetProperty("$screen_name").GetString()));
        var trail = reports[0].GetProperty("$trail");
        Assert.Equal("event", trail[0].GetProperty("kind").GetString());
        Assert.Equal("screen", trail[1].GetProperty("kind").GetString());
        Assert.Equal("Order 8841", trail[1].GetProperty("message").GetString());
    }

    [Fact]
    public async Task ScreenValidatesNamesEvenWhileOptedOut()
    {
        await using var c = Open();
        c.OptOut();
        c.Screen("Settings");
        c.Screen(null!);
        c.CaptureError(new Exception("ignored"));
        Assert.Equal(0, c.TrailCount);
        c.OptIn();
        c.CaptureError(new Exception("first"));
        var expected = new string('a', 199) + "😀";
        c.Screen(expected + "x");
        c.Screen("");
        c.CaptureError(new Exception("second"));
        await c.FlushAsync();

        Assert.Equal(3, warnings.Count);
        Assert.All(warnings, warning => Assert.StartsWith("duckpanel: ", warning));
        var reports = Events().Select(e => e.GetProperty("props")).ToArray();
        Assert.Equal("Settings", reports[0].GetProperty("$screen_name").GetString());
        Assert.Equal(expected, reports[1].GetProperty("$screen_name").GetString());
        Assert.Equal(expected, Assert.Single(reports[1].GetProperty("$trail").EnumerateArray()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task ErrorPathsIncludeMechanismBeforeAndAfterHook()
    {
        var seen = new List<object?>();
        options.BeforeSend = report =>
        {
            seen.Add(report["$mechanism"]);
            return report;
        };
        await using (var c = Open())
        {
            c.CaptureError(new Exception("manual"));
            c.CaptureLog("Log", "log", new(), true);
            c.CaptureUnhandled(new Exception("fatal"), true);
            c.CaptureUnhandled(new Exception("nonfatal"), false);
            await c.FlushAsync();
        }

        Assert.Equal(4, seen.Count);
        Assert.All(seen, value => Assert.Equal("exception", value));
        var reports = Events().Select(e => e.GetProperty("props")).ToArray();
        Assert.All(reports, report =>
        {
            Assert.Equal("exception", report.GetProperty("$mechanism").GetString());
            Assert.False(report.TryGetProperty("$screen_name", out _));
        });
        Assert.Equal(new[] { true, true, false, false }, reports.Select(p => p.GetProperty("$handled").GetBoolean()));
        Assert.Equal(new[] { false, false, true, false }, reports.Select(p => p.GetProperty("$fatal").GetBoolean()));
    }

    [Theory]
    [InlineData("original")]
    [InlineData("subset")]
    [InlineData("none")]
    [InlineData("trim")]
    public async Task ProbeFrames(string edit)
    {
        if (edit != "original") options.BeforeSend = report =>
        {
            var frames = (List<object?>)report["$frames"]!;
            if (edit == "none") frames.Clear();
            if (edit == "subset") frames.RemoveAll(f =>
                ((string)((Dictionary<string, object?>)f!)["function"]!).StartsWith("System."));
            if (edit == "trim")
                frames.InsertRange(1, Enumerable.Range(0, 70).Select(_ =>
                    new Dictionary<string, object?> { ["function"] = new string('x', 1024) }));
            return report;
        };
        await using var c = Open();
        try { Probe.Call(edit is "subset" or "trim"); }
        catch (Exception error) { c.CaptureError(error); }
        await Next();
        var props = Events().Single().GetProperty("props");
        var replay = Wire.Event("$error", 1, "id", props);
        using var doc = JsonDocument.Parse(Json.Write(replay));
        var report = doc.RootElement.GetProperty("props");
        if (edit == "none")
        {
            Assert.False(report.TryGetProperty("$modules", out _));
            return;
        }
        var module = Assert.Single(report.GetProperty("$modules").EnumerateArray());
        var frames = report.GetProperty("$frames");
        var frame = frames[0];
        Assert.Equal("dotnet", frame.GetProperty("kind").GetString());
        Assert.Equal(0, frame.GetProperty("module").GetInt32());
        if (edit == "trim")
        {
            Assert.Equal(typeof(object).Module.Name, module.GetProperty("name").GetString());
            return;
        }
        Assert.Equal("Probe.Throw", frame.GetProperty("function").GetString());
        Assert.True(frame.GetProperty("in_app").GetBoolean());
        Assert.Equal(typeof(Probe).GetMethod("Throw")!.MetadataToken, frame.GetProperty("token").GetInt32());
        Assert.True(frame.GetProperty("il").GetInt32() >= 0);
        foreach (var key in new[] { "file", "line", "column" }) Assert.False(frame.TryGetProperty(key, out _));
        Assert.Equal("dotnet", frames[1].GetProperty("kind").GetString());
        Assert.Equal(0, frames[1].GetProperty("module").GetInt32());
        Assert.Equal(typeof(Probe).GetMethod("Call")!.MetadataToken, frames[1].GetProperty("token").GetInt32());
        Assert.EndsWith("DeliveryTests.cs", frames[2].GetProperty("file").GetString());
        Assert.False(frames[2].TryGetProperty("kind", out _));
        Assert.Equal("NoPdbProbe.dll", module.GetProperty("name").GetString());
        Assert.Equal(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), module.GetProperty("arch").GetString());
        using var pe = new PEReader(File.OpenRead(typeof(Probe).Assembly.Location));
        var entry = pe.ReadDebugDirectory().Single(e => e.Type == DebugDirectoryEntryType.CodeView);
        Assert.Equal($"{pe.ReadCodeViewDebugDirectoryData(entry).Guid:D}-{entry.Stamp:x8}", module.GetProperty("debug_id").GetString());
    }

    [Fact]
    public async Task FramePositionsUseOnlyKnownCoordinates()
    {
        static int Line([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;
        await using var c = Open();
        int expected = 0;
        try
        {
            expected = Line() + 1;
            ArgumentNullException.ThrowIfNull((object?)null);
        }
        catch (ArgumentNullException error) { c.CaptureError(error); }

        await Next();
        var frames = Events().Single().GetProperty("props").GetProperty("$frames").EnumerateArray().ToArray();
        var app = frames.First(f => f.GetProperty("in_app").GetBoolean());
        Assert.EndsWith("DeliveryTests.cs", app.GetProperty("file").GetString());
        Assert.Equal(expected, app.GetProperty("line").GetInt32());
        Assert.Equal(12, app.GetProperty("column").GetInt32());
        Assert.Contains(frames, f => !f.TryGetProperty("file", out _) && !f.TryGetProperty("column", out _));
        foreach (var frame in frames)
        {
            if (frame.TryGetProperty("file", out var file)) Assert.False(string.IsNullOrEmpty(file.GetString()));
            if (frame.TryGetProperty("line", out var line)) Assert.True(line.GetInt32() > 0);
        }
    }

    [Fact]
    public async Task UnhandledSkipsOnlyCancellationsAndContainsHookFailures()
    {
        await using (var c = Open())
        {
            var cancelled = new OperationCanceledException();
            var task = new TaskCanceledException();
            c.CaptureUnhandled(cancelled, true);
            c.CaptureUnhandled(task, false);
            c.CaptureUnhandled(new AggregateException(cancelled, new AggregateException(task)), true);
            c.CaptureUnhandled(new AggregateException(task, new InvalidOperationException()), false);
            await c.FlushAsync();
        }
        Assert.Empty(warnings);
        Assert.Equal("AggregateException", Assert.Single(Events()).GetProperty("props").GetProperty("$error_type").GetString());

        options.BeforeSend = _ => throw new InvalidOperationException();
        await using var client = Open();
        client.CaptureUnhandled(new Exception(), true);
        Assert.Contains("duckpanel: cannot capture error", warnings);
    }

    [Fact]
    public async Task ManualReportIncludesStackTrailAndContext()
    {
        options.Release = "1+2";
        options.Environment = "development";
        await using var c = Open();
        c.Track("step", new { index = 2 });
        try { throw new InvalidOperationException("failure"); }
        catch (Exception ex) { c.CaptureError(ex, new { detail = new string('x', 10000) }); }
        await Next();
        var e = Events()[1];
        Assert.Equal("$error", e.GetProperty("event").GetString());
        var p = e.GetProperty("props");
        Assert.Equal("InvalidOperationException", p.GetProperty("$error_type").GetString());
        Assert.True(p.GetProperty("$handled").GetBoolean());
        Assert.False(p.GetProperty("$fatal").GetBoolean());
        Assert.True(p.GetProperty("$frames")[0].GetProperty("in_app").GetBoolean());
        Assert.Equal(2, p.GetProperty("$trail")[0].GetProperty("data").GetProperty("index").GetInt32());
        Assert.Equal(10000, p.GetProperty("$context").GetProperty("detail").GetString()!.Length);
        Assert.Equal("1+2", p.GetProperty("$release").GetString());
        Assert.Equal("development", p.GetProperty("$environment").GetString());
        Assert.True(p.TryGetProperty("$platform", out _));
    }

    [Fact]
    public async Task ErrorBudgetDropsSuperAndCutsWholeCharacters()
    {
        await using var c = Open();
        c.Register(new { huge = new string('x', 66000) });
        c.CaptureError(new Exception(new string('界', 3000)), new { huge = new string('x', 64000) });
        await c.FlushAsync();
        var p = Assert.Single(Events()).GetProperty("props");
        Assert.False(p.TryGetProperty("huge", out _));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(p.GetRawText()) <= 65536);
        Assert.Equal(new string('界', 2730), p.GetProperty("$error_message").GetString());
    }

    [Fact]
    public async Task HookRunsBeforeSlidingLimitAndOnlyForErrors()
    {
        var now = DateTimeOffset.UtcNow;
        options.UtcNow = () => now;
        int calls = 0;
        options.BeforeSend = report =>
        {
            if (++calls == 1) return null;
            report["$error_message"] = "edited";
            return report;
        };
        await using var c = Open();
        c.Track("start");
        for (int i = 0; i < 8; i++) c.CaptureError(new Exception(i.ToString()));
        now = now.AddSeconds(60);
        c.CaptureError(new Exception());
        await c.FlushAsync();
        Assert.Equal(9, calls);
        Assert.Equal(7, Events().Length);
        Assert.Equal(2, Events().Last().GetProperty("props").GetProperty("$repeats").GetInt32());
    }

    [Fact]
    public void FullLimiterAdmitsNewKeyAndEvictsLeastRecentlySeen()
    {
        var limiter = new ErrorLimiter();
        for (int i = 0; i < 1000; i++)
            for (int j = 0; j < 5; j++) Assert.Equal(0, limiter.Admit(i.ToString(), 0));
        Assert.Null(limiter.Admit("0", 1));
        Assert.Equal(0, limiter.Admit("new", 2));
        Assert.Equal(1000, limiter.Count);
        Assert.Null(limiter.Admit("0", 3));
        Assert.Equal(0, limiter.Admit("1", 4));
        Assert.Equal(0, limiter.Admit("another", 60000));
        Assert.Equal(3, limiter.Count);
    }

    [Fact]
    public async Task BadInputWarnsAndDisabledCaptureSkipsHook()
    {
        await using (var c = Open())
        {
            c.CaptureError(null!);
            c.CaptureError(new Exception(), new object[] { 1 });
        }
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.StartsWith("duckpanel: ", w));
        options.CaptureErrors = false;
        options.BeforeSend = _ => throw new Exception();
        await using (var c = Open()) c.CaptureError(new Exception());
        Assert.Equal(2, warnings.Count);
        Assert.Single(Events());
    }

    [Fact]
    public async Task ReportIsDurableBeforeReturnAndKeepsNewestCrumbs()
    {
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        respond = () => gate.Task;
        await using var c = Open();
        try
        {
            for (int i = 0; i < 45; i++) c.Track("step", new { index = i, data = new string('x', 1800) });
            c.Track("last", new { data = new string('x', 2100) });
            c.CaptureError(new Exception("durable"));
            var saved = JsonSerializer.Deserialize<DeliveryState>(File.ReadAllText(directory.GetFiles("*.json").Single().FullName))!;
            var p = Parse(Assert.Single(saved.Outbox).Body).GetProperty("events")[46].GetProperty("props");
            var crumbs = p.GetProperty("$trail").EnumerateArray().ToArray();
            Assert.InRange(crumbs.Length, 2, 45);
            Assert.Equal("last", crumbs.Last().GetProperty("message").GetString());
            Assert.False(crumbs.Last().TryGetProperty("data", out _));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(p.GetRawText()) <= 65536);
        }
        finally { gate.SetResult(204); }
    }

    [Fact]
    public async Task HookKeepsEditsAndDropsUnsupportedValues()
    {
        options.BeforeSend = report =>
        {
            var context = (IDictionary<string, object?>)report["$context"]!;
            context["edited"] = new List<object?> { 42L, null, true, 1.25, "ok", new object() };
            return report;
        };
        await using var client = Open();
        client.CaptureError(new Exception("test"), new { n = 1 });
        await client.FlushAsync();
        Assert.Equal("[42,null,true,1.25,\"ok\"]", Props(Assert.Single(Events())).GetProperty("$context").GetProperty("edited").GetRawText());
        Assert.StartsWith("duckpanel: ", Assert.Single(warnings));
    }

    [Fact]
    public async Task SummariesShareFirstMeasurementDeadline()
    {
        double ms = 123;
        options.MonotonicClock = () => ms;
        await using var c = Open();
        foreach (var value in new[] { 3, 4, 5, 16, 17, 18, 700, 701, 2001 }) c.RecordFrame(value);
        await c.CheckDueAsync();
        ms += 59999;
        c.Screen("home");
        c.RecordFrame(4.5);
        c.RecordCall("/", "get", 10, 499);
        c.RecordCall("/", "GET", 11, 500);
        c.RecordCall("/", "get", 30001, null);
        c.RecordCall("/", "post", 5, 200);
        await c.CheckDueAsync();
        await c.FlushAsync();
        Assert.Empty(bodies);
        ms++;
        await c.CheckDueAsync();
        await c.FlushAsync();
        var events = Events();
        Assert.Equal(4, events.Length);
        Assert.All(events, e => Assert.False(Props(e).TryGetProperty("$session_id", out _)));
        Assert.All(events, e => Assert.False(Props(e).TryGetProperty("$session_start", out _)));
        JsonElement Find(string name, string key, string value) =>
            Props(events.Single(e => e.GetProperty("event").GetString() == name && Props(e).GetProperty(key).GetString() == value));
        var get = Find("$network_stats", "$method", "GET");
        var post = Find("$network_stats", "$method", "POST");
        Assert.Equal("/", get.GetProperty("$endpoint").GetString());
        Assert.Equal(2, get.GetProperty("$failed").GetInt32());
        Assert.Equal(0, post.GetProperty("$failed").GetInt32());
        static int[] Counts(JsonElement props) => props.GetProperty("$buckets").Deserialize<int[]>()!;
        Assert.Equal(new[] { 2, 1, 0, 2, 1, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 1 }, Counts(Find("$frame_stats", "$scene", "unknown")));
        Assert.Equal(1, Counts(Find("$frame_stats", "$scene", "home"))[1]);
        Assert.Equal(new[] { 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 }, Counts(get));
        Assert.Equal(new[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Counts(post));
    }

    [Fact]
    public async Task SummaryCapsKeepFirstNames()
    {
        await using (var c = Open())
        {
            for (int i = 0; i < 11; i++)
            {
                c.Screen($"s{i}");
                c.RecordFrame(1);
            }
            for (int i = 0; i < 51; i++) c.RecordCall($"/{i}", "get", 1, null);
        }
        var props = Events().Select(Props).ToArray();
        string[] Names(string key) => props.Where(p => p.TryGetProperty(key, out _)).Select(p => p.GetProperty(key).GetString()!).Order().ToArray();
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"s{i}").Append("other").Order(), Names("$scene"));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"/{i}").Append("other").Order(), Names("$endpoint"));
        Assert.Equal("OTHER", props.Single(p => p.TryGetProperty("$endpoint", out var e) && e.GetString() == "other").GetProperty("$method").GetString());
    }

    [Fact]
    public async Task SummaryBackgroundAndClosePreserveSessionTimeout()
    {
        var now = DateTimeOffset.UnixEpoch;
        options.UtcNow = () => now;
        await using (var c = Open())
        {
            c.Track("before");
            now = now.AddMinutes(25);
            c.RecordFrame(-1);
            c.RecordFrame(double.NaN);
            c.RecordCall("/", "get", double.PositiveInfinity, null);
            c.RecordFrame(1);
            c.SaveAndFlush();
            await c.FlushAsync();
            Assert.Equal(2, Events().Length);
            now = now.AddMinutes(6);
            c.Track("after");
            c.RecordFrame(2);
            c.Reset();
        }
        Assert.Equal(3, warnings.Count(w => w.StartsWith("duckpanel: ")));
        var events = Events();
        Assert.Equal(new[] { "before", "$frame_stats", "after", "$frame_stats" }, events.Select(e => e.GetProperty("event").GetString()));
        Assert.NotEqual(Props(events[0]).GetProperty("$session_id").GetString(), Props(events[2]).GetProperty("$session_id").GetString());
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task SummaryCollectionRespectsSwitchesSamplingAndOptOut(bool enabled, double rate)
    {
        options.Performance.Frames = options.Performance.Network = enabled;
        options.PerformanceSampleRate = rate;
        await using (var c = Open())
        {
            c.RecordFrame(1);
            c.RecordCall("/", "get", 2, null);
            if (enabled && rate == 1)
            {
                c.OptOut();
                c.RecordFrame(1);
                c.RecordCall("/", "get", 2, null);
                c.OptIn();
            }
        }
        Assert.Empty(bodies);
    }
}
