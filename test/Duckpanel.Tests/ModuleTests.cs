using Map = System.Collections.Generic.Dictionary<string, object?>;

namespace Duckpanel.Tests;

public class ModuleTests
{
    [Theory]
    [InlineData(10, 50)]
    [InlineData(501, 31)] // 512 bytes per object plus array delimiters
    [InlineData(502, 0)]
    public void ModuleLimits(int length, int expected)
    {
        var frames = new List<object?>();
        var modules = new List<object?>();
        for (int i = 0; i < 51; i++)
        {
            modules.Add(new Map { ["name"] = i.ToString().PadLeft(length, 'x') });
            frames.Add(new Map
            {
                ["kind"] = "dotnet",
                ["module"] = (long)i,
                ["token"] = 1,
                ["il"] = 0,
                ["function"] = "Call",
                ["in_app"] = true
            });
        }
        var report = new Map { ["$frames"] = frames, ["$modules"] = modules };
        DuckpanelClient.NormalizeModules(report);
        if (expected == 0) Assert.False(report.ContainsKey("$modules"));
        else Assert.Equal(expected, ((List<object?>)report["$modules"]!).Count);
        var fallback = (Map)frames[expected]!;
        Assert.Equal(new Map { ["function"] = "Call", ["in_app"] = true }, fallback);
    }
}
