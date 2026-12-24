namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private sealed class FieldsOnly
    {
        private readonly string secret = "private value";
        public override string ToString() => secret;
    }

    [Fact]
    public async Task WarnsOnceForMissingGetters()
    {
        await using var client = Open();
        client.Track("empty", new { });
        Assert.Empty(warnings);
        client.Track("normal", new { level = 3 });
        Assert.Empty(warnings);

        client.Track("first", new FieldsOnly());
        Assert.Equal("duckpanel: an object's properties were removed by code stripping; pass a Dictionary<string, object> or keep the type in link.xml", Assert.Single(warnings));
        client.Track("second", new FieldsOnly());
        Assert.Single(warnings);
    }
}
