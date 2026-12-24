using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;


namespace Duckpanel.Tests;

public class SummaryTests
{
    [Fact]
    public void DeadlineUsesRemainingMonotonicTime()
    {
        Assert.Equal(60123L, DuckpanelClient.SummaryDeadline(123, 60000));
        Assert.Equal(124L, DuckpanelClient.SummaryDeadline(123, 0.25));
    }

    [Fact]
    public void BothLaddersIncludeEachUpperBound()
    {
        void Check(bool frame, int[] bounds)
        {
            for (int i = 0; i < bounds.Length; i++)
            {
                Assert.Equal(i, DuckpanelClient.Bucket(frame, bounds[i]));
                Assert.Equal(i + 1, DuckpanelClient.Bucket(frame, bounds[i] + 1));
            }
        }
        Check(true, [4, 8, 12, 17, 25, 33, 50, 75, 100, 150, 250, 400, 700, 1000, 2000]);
        Check(false, [10, 25, 50, 100, 150, 250, 400, 600, 1000, 1500, 2500, 4000, 6000, 10000, 30000]);
    }
}

public sealed class FrameTests : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly WebApplication server;
    private readonly List<JsonElement> events = new();
    private readonly ManualResetEventSlim resume = new();
    private readonly TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double now;
    private DuckpanelClient client = null!;

    public FrameTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        server = builder.Build();
        server.MapPost("/v1/batch", async context =>
        {
            using var gzip = new GZipStream(context.Request.Body, CompressionMode.Decompress);
            var batch = await JsonSerializer.DeserializeAsync<JsonElement>(gzip);
            events.AddRange(batch.GetProperty("events").EnumerateArray());
            context.Response.StatusCode = 204;
        });
    }

    public async Task InitializeAsync()
    {
        await server.StartAsync();
        client = new("key", new()
        {
            Endpoint = server.Urls.Single(),
            StorageDirectory = directory.FullName,
            MonotonicClock = () => now,
            UtcNow = () => DateTimeOffset.UnixEpoch,
            Logger = message =>
            {
                if (message != "duckpanel: screen requires a name") return;
                paused.TrySetResult();
                resume.Wait();
            }
        });
        client.Screen("");
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public async Task DisposeAsync()
    {
        resume.Set();
        await client.DisposeAsync();
        resume.Dispose();
        await server.DisposeAsync();
        directory.Delete(true);
    }

    private static int Count(JsonElement item) =>
        item.GetProperty("props").GetProperty("$buckets").Deserialize<int[]>()!.Sum();

    [Fact]
    public async Task RecordingDoesNotAllocate()
    {
        resume.Set();
        for (int i = 0; i < 100; i++) client.RecordFrame(16);
        await client.CheckDueAsync();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) client.RecordFrame(16);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowUsesRecordedTime(bool atBoundary)
    {
        client.RecordFrame(16);
        now = 59999;
        client.RecordFrame(16);
        now = 60000;
        if (atBoundary) client.RecordFrame(16);
        resume.Set();
        await client.CheckDueAsync();
        await client.FlushAsync();
        Assert.Equal(2, Count(Assert.Single(events)));
        await client.DisposeAsync();
        Assert.Equal(atBoundary ? new[] { 2, 1 } : new[] { 2 }, events.Select(Count));
    }

    [Fact]
    public async Task ScreenSeparatesPendingFrames()
    {
        client.RecordFrame(16);
        client.Screen("B");
        client.RecordFrame(16);
        resume.Set();
        await client.DisposeAsync();
        Assert.Equal(new[] { "B", "unknown" }, events.Select(e =>
            e.GetProperty("props").GetProperty("$scene").GetString()).Order(StringComparer.Ordinal));
        Assert.All(events, e => Assert.Equal(1, Count(e)));
    }

    [Fact]
    public async Task OptOutDiscardsPendingFrames()
    {
        client.RecordFrame(16);
        resume.Set();
        client.OptOut();
        client.OptIn();
        await client.DisposeAsync();
        Assert.Empty(events);
    }

    [Fact]
    public async Task PendingFramesAreBounded()
    {
        for (int i = 0; i < 1500; i++) client.RecordFrame(16);
        resume.Set();
        await client.DisposeAsync();
        Assert.Equal(1024, Count(Assert.Single(events)));
    }
}
