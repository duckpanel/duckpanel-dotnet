namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private void SaveHang(DuckpanelClient client, bool pause = false)
    {
        double now = 0;
        using var watch = new HangWatchdog(client, () => now, () => false);
        watch.Beat();
        now = 2000;
        watch.Poll();
        if (pause)
        {
            Assert.True(File.Exists(Saved));
            watch.Pause();
            Assert.False(File.Exists(Saved));
        }
    }

    [Fact]
    public async Task PauseDiscardsSampledHangBeforeRestart()
    {
        options.NativeSampler = () => Header + Stack;
        await using (var client = Open())
            SaveHang(client, pause: true);

        await using var next = Open();
        next.RecoverNative();
        await next.FlushAsync();
        Assert.Empty(Events());
        Assert.False(File.Exists(Saved));
    }

    [Fact]
    public async Task RaisingHangThresholdWithoutSamplerDoesNotWarn()
    {
        options.HangThresholdMs = 3000;
        await using var client = Open();
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(100, 500)]
    [InlineData(double.NaN, 2000)]
    [InlineData(double.PositiveInfinity, 2000)]
    public async Task HangSettings(double value, double expected)
    {
        Assert.Equal(2000, options.HangErrorMs);
        options.NativeSampler = () => null;
        options.HangErrorMs = value;
        await using var client = Open();
        Assert.Equal(expected, client.HangErrorMs);
        Assert.StartsWith(value == 100 ? "duckpanel: hang_error_ms clamped to 500" : "duckpanel: hang_error_ms", Assert.Single(warnings));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(-1, true, true)]
    [InlineData(2000, false, true)]
    [InlineData(2000, true, false)]
    public async Task SamplingDisabled(double ms, bool errors, bool hangs)
    {
        options.HangErrorMs = ms;
        options.CaptureErrors = errors;
        options.Performance.Hangs = hangs;
        int calls = 0;
        options.NativeSampler = () => { calls++; return Header + Stack; };
        await using var client = Open();
        SaveHang(client);
        Assert.Equal(0, calls);
        Assert.False(File.Exists(Saved));
    }

    [Fact]
    public async Task WatchdogGates()
    {
        double now = 0;
        bool debugging = false;
        int calls = 0;
        options.NativeSampler = () => { calls++; return null; };
        options.PerformanceSampleRate = 0;
        await using var client = Open();
        using var watch = new HangWatchdog(client, () => now, () => debugging);
        watch.Beat();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) watch.Beat();
        Assert.Equal(start, GC.GetAllocatedBytesForCurrentThread());
        now = 1999;
        watch.Poll();
        Assert.Equal(0, calls);
        now++;
        debugging = true;
        watch.Poll();
        Assert.Equal(0, calls);
        debugging = false;
        watch.Poll();
        watch.Poll();
        Assert.Equal(1, calls);
        Assert.False(File.Exists(Saved));
        watch.Beat();
        watch.Pause();
        now += 3000;
        watch.Poll();
        watch.Resume();
        watch.Poll();
        Assert.Equal(1, calls);
        watch.Beat();
        now += 2000;
        watch.Poll();
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(1999)]
    [InlineData(2500)]
    [InlineData(0)]
    public async Task HangOutcome(int duration)
    {
        options.NativeSampler = () => Header + "text 1 Tick\n" + Stack;
        options.PerformanceSampleRate = 0;
        options.Environment = "staging";
        await using (var client = Open())
        {
            client.Screen("play");
            SaveHang(client);
            Assert.True(File.Exists(Saved));
            if (duration != 0) client.RecordHang(duration);
            await client.FlushAsync();
        }
        options.Environment = "production";
        await using var next = Open();
        next.RecoverNative();
        await next.FlushAsync();
        Assert.False(File.Exists(Saved));
        var events = Events();
        Assert.Equal(duration == 0 ? 0 : 1, events.Count(e => e.GetProperty("event").GetString() == "$hang"));
        if (duration == 1999) { Assert.Single(events); return; }
        var props = Props(Assert.Single(events, e => e.GetProperty("event").GetString() == "$error"));
        Assert.Equal("Hang", props.GetProperty("$error_type").GetString());
        Assert.Equal("hang", props.GetProperty("$mechanism").GetString());
        Assert.Equal(duration == 0, props.GetProperty("$fatal").GetBoolean());
        Assert.Equal("play", props.GetProperty("$screen_name").GetString());
        Assert.Equal("staging", props.GetProperty("$environment").GetString());
        Assert.Equal("Tick", props.GetProperty("$frames")[0].GetProperty("function").GetString());
    }
}
