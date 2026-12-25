using System.Text.Json.Nodes;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task ResetRefreshesCrashContext()
    {
        byte[] context = [];
        options.CrashContext = bytes => context = bytes;
        await using var c = Open();
        c.Group("team", "old");
        var before = JsonNode.Parse(context)!.AsObject();
        Assert.True(before.ContainsKey("$groups"));
        c.Reset();
        var after = JsonNode.Parse(context)!.AsObject();
        Assert.False(after.ContainsKey("$groups"));
        Assert.NotEqual(before["$session_id"]!.ToString(), after["$session_id"]!.ToString());
    }

    [Fact]
    public async Task RefusedGroupSetKeepsPreviousAccount()
    {
        await using var c = Open();
        c.Group("team", "old");
        string[] keys = ["$platform", "$os", "$os_version", "$locale", "$app_version", "$session_id"];
        c.Register(keys.Concat(Enumerable.Range(0, 253 - keys.Length).Select(i => $"key{i}"))
            .ToDictionary(key => key, _ => "value"));
        c.Group("team", "new", new { plan = "pro" });
        c.Track("check");
        await c.FlushAsync();
        Assert.Contains("duckpanel: more than 255 properties", warnings);
        Assert.Equal("old", Props(Assert.Single(Events())).GetProperty("$groups").GetProperty("team").GetString());
    }

    [Fact]
    public async Task CallerGroupsCannotOverrideRememberedAccounts()
    {
        await using var c = Open();
        c.Group("team", "real");
        var spoof = new Dictionary<string, object> { ["$groups"] = new { team = "fake" } };
        c.Register(spoof);
        Assert.Contains("duckpanel: $groups is reserved, ignored", warnings);
        warnings.Clear();
        c.Track("check", spoof);
        await c.FlushAsync();
        Assert.Contains("duckpanel: $groups is reserved, ignored", warnings);
        Assert.Equal("real", Props(Assert.Single(Events())).GetProperty("$groups").GetProperty("team").GetString());
    }

    [Fact]
    public async Task GroupsSurviveRestartAndStayOffPerformanceEvents()
    {
        string id = new string('x', 254) + "😀";
        await using (var first = Open())
        {
            first.Group("team", id, new { plan = "pro" });
            await first.FlushAsync();
        }
        var set = Assert.Single(Events());
        Assert.Equal("$group_set", set.GetProperty("event").GetString());
        var p = Props(set);
        Assert.Equal("team", p.GetProperty("$group_type").GetString());
        Assert.Equal(id, p.GetProperty("$group_id").GetString());
        Assert.Equal("pro", p.GetProperty("$set").GetProperty("plan").GetString());
        Assert.Equal(id, p.GetProperty("$groups").GetProperty("team").GetString());

        await using var c = Open();
        c.OptOut();
        c.Group("team", "ignored");
        c.OptIn();
        c.CaptureError(new Exception());
        c.Time("load");
        c.TimeEnd("load");
        c.RecordAppStart(100, "cold");
        c.Group("team", null);
        c.Track("forgot");
        c.Group("team", id);
        c.Reset();
        c.Track("reset");
        await c.FlushAsync();
        var events = Events();
        Assert.Equal(["$group_set", "$error", "$timing", "$app_start", "forgot", "reset"],
            events.Select(e => e.GetProperty("event").GetString()));
        Assert.Equal(id, Props(events[1]).GetProperty("$groups").GetProperty("team").GetString());
        Assert.All(events.Skip(2), e => Assert.False(Props(e).TryGetProperty("$groups", out _)));
    }

    [Fact]
    public async Task LegacyStateLoadsWithoutGroups()
    {
        await using (var c = Open()) c.Identify("known");
        var file = directory.GetFiles("*.json").Single();
        var saved = JsonNode.Parse(File.ReadAllText(file.FullName))!.AsObject();
        saved.Remove("Groups");
        File.WriteAllText(file.FullName, saved.ToJsonString());
        var state = new Storage("a+b", directory.FullName, warnings.Enqueue).Load();
        Assert.Equal("known", state.DistinctId);
        Assert.Empty(state.Groups);
    }

    [Theory]
    [InlineData("A", "new")]
    [InlineData("a", "")]
    [InlineData("a", "long")]
    [InlineData("f", "new")]
    [InlineData("a", "array")]
    [InlineData("a", "oversize")]
    [InlineData("a", "reserved")]
    public async Task InvalidGroupLeavesAccountsAlone(string type, string id)
    {
        await using var c = Open();
        foreach (char key in type == "f" ? "abcde" : "a") c.Group(key.ToString(), "old");
        if (id == "reserved") c.Track("$group_set");
        else c.Group(type, id == "long" ? new string('x', 256) : id,
            id == "array" ? Array.Empty<int>() : new { value = new string('x', id == "oversize" ? 8192 : 1) });
        c.Track("check");
        await c.FlushAsync();
        Assert.NotEmpty(warnings);
        var groups = Props(Assert.Single(Events())).GetProperty("$groups");
        Assert.Equal(type == "f" ? 5 : 1, groups.EnumerateObject().Count());
        Assert.Equal("old", groups.GetProperty("a").GetString());
    }
}
