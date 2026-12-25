namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    [Theory]
    [InlineData("track")]
    [InlineData("app")]
    [InlineData("error")]
    [InlineData("refused")]
    [InlineData("filtered")]
    [InlineData("opted out")]
    public async Task MarksFirstQueuedEvent(string first)
    {
        if (first == "filtered") options.BeforeSend = _ => null;
        await using var client = Open();
        if (first == "opted out")
        {
            client.OptOut();
            client.Track("ignored");
            client.OptIn();
        }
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
    public async Task OrdinaryEventsKeepScreenAtQueueTime()
    {
        await using var client = Open();
        client.Track("first");
        client.Screen("Shop");
        client.Track("browse");
        client.Screen("Cart");
        client.Track("checkout");
        client.Identify("user");
        client.SetUserProperties(new { level = 1 });
        client.SetOnce(new { start = 1 });
        client.Increment("orders");
        client.Track("override", new Dictionary<string, string> { ["$screen_name"] = "Custom" });
        await client.FlushAsync();

        var events = Events();
        Assert.False(Props(events[0]).TryGetProperty("$screen_name", out _));
        Assert.Equal(["Shop", "Cart", "Cart", "Cart", "Cart", "Cart", "Custom"],
            events.Skip(1).Select(e => Props(e).GetProperty("$screen_name").GetString()));
    }

    [Theory]
    [InlineData("mark")]
    [InlineData("screen")]
    [InlineData("groups")]
    public async Task SessionFieldsCountTowardPropertyLimit(string field)
    {
        // Override automatic keys so the merged map has exactly 255 properties before the extra field.
        string[] keys = ["$platform", "$os", "$os_version", "$locale", "$app_version", "$session_id"];
        var properties = keys.Concat(Enumerable.Range(0, 255 - keys.Length).Select(i => $"key{i}"))
            .ToDictionary(key => key, _ => "value");
        await using var client = Open();
        if (field != "mark")
        {
            client.Track("first");
            if (field == "groups") client.Group("team", "one");
            else client.Screen("Shop");
        }
        client.Track("full", properties);
        client.Track("next");
        await client.FlushAsync();
        Assert.Contains("duckpanel: more than 255 properties", warnings);
        var next = Assert.Single(Events().Skip(field == "mark" ? 0 : 1));
        Assert.Equal("next", next.GetProperty("event").GetString());
        if (field == "mark") Assert.True(Props(next).GetProperty("$session_start").GetBoolean());
    }

    [Fact]
    public async Task OversizedErrorLeavesSessionMarkForNextEvent()
    {
        options.BeforeSend = report =>
        {
            report["extra"] = new string('x', 65536);
            return report;
        };
        await using var client = Open();
        client.CaptureError(new Exception());
        client.Track("next");
        await client.FlushAsync();
        Assert.Contains("duckpanel: cannot capture error", warnings);
        Assert.True(Props(Assert.Single(Events())).GetProperty("$session_start").GetBoolean());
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
