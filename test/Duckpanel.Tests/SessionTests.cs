namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    [Theory]
    [InlineData("track")]
    [InlineData("app")]
    [InlineData("error")]
    [InlineData("refused")]
    [InlineData("filtered")]
    public async Task MarksFirstQueuedEvent(string first)
    {
        if (first == "filtered") options.BeforeSend = _ => null;
        await using var client = Open();
        if (first == "refused") client.Track("");
        if (first == "filtered") client.CaptureError(new Exception());
        if (first == "app") client.RecordAppStart(100, "cold");
        else if (first == "error") client.CaptureError(new Exception());
        else client.Track("first");
        client.Track("second");
        await client.FlushAsync();
        Assert.Collection(Events(),
            e => Assert.True(Props(e).GetProperty("$session_start").GetBoolean()),
            e => Assert.False(Props(e).TryGetProperty("$session_start", out _)));
    }

    [Fact]
    public async Task MarksAgainAfterIdleAndReset()
    {
        var now = DateTimeOffset.UtcNow;
        options.UtcNow = () => now;
        await using var client = Open();
        client.Track("first");
        await client.FlushAsync();
        now = now.AddMinutes(31);
        client.Track("idle");
        client.Reset();
        client.Track("reset");
        await client.FlushAsync();
        Assert.Equal(3, Events().Length);
        Assert.All(Events(), e => Assert.True(Props(e).GetProperty("$session_start").GetBoolean()));
    }

    [Fact]
    public async Task DropsReservedProperties()
    {
        string[] keys = ["$session_start", "$groups", "$referrer_host", "$utm_source", "$utm_medium",
            "$utm_campaign", "$utm_term", "$utm_content"];
        var values = keys.ToDictionary(k => k, _ => false);
        await using var client = Open();
        client.Register(new { keep = true });
        client.Register(values);
        await client.FlushAsync();
        Assert.NotEmpty(warnings);
        warnings.Clear();
        client.Track("first", values);
        client.Track("second", values);
        await client.FlushAsync();
        Assert.NotEmpty(warnings);
        var events = Events();
        Assert.True(Props(events[0]).GetProperty("$session_start").GetBoolean());
        Assert.False(Props(events[1]).TryGetProperty("$session_start", out _));
        foreach (var e in events)
        {
            Assert.True(Props(e).GetProperty("keep").GetBoolean());
            foreach (var key in keys.Skip(1)) Assert.False(Props(e).TryGetProperty(key, out _));
        }
    }
}
