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
