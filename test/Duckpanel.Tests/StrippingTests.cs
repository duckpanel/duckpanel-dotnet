namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private sealed class FieldsOnly
    {
        private readonly string secret = "private value";
        public override string ToString() => secret;
    }

    private struct Point
    {
        public int X, Y;
    }

    [Fact]
    public async Task WarnsOnceForMissingGetters()
    {
        await using var client = Open();
        client.Track("empty", new { });
        Assert.Empty(warnings);
        client.Track("normal", new { level = 3 });
        Assert.Empty(warnings);

        // Exercise all negative cases before consuming the process-wide warning.
        client.Track("enum", new { day = DayOfWeek.Monday });
        Assert.Empty(warnings);
        client.Track("point", new Point { X = 1, Y = 2 });
        Assert.Empty(warnings);

        client.Track("first", new FieldsOnly());
        Assert.Equal("duckpanel: an object's properties were removed by code stripping; pass a Dictionary<string, object> or keep the type in link.xml", Assert.Single(warnings));
        client.Track("second", new FieldsOnly());
        Assert.Single(warnings);
    }
}
