using System.Text.Json;

namespace Duckpanel.Tests;

public class SdkTests
{
    [Fact]
    public void ReportsSdkIdentity()
    {
        Assert.Equal("dotnet", Sdk.Name);
        Assert.Equal("0.1.0", Sdk.Version);

        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../unity/io.duckpanel.unity/package.json");
        using var package = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(Sdk.Version, package.RootElement.GetProperty("version").GetString());
    }

    [Theory]
    [InlineData("/orders/8841", "/orders/*")]
    [InlineData("/orders/8841?tab=items", "/orders/*")]
    [InlineData("/docs/v1/intro#top", "/docs/v1/intro")]
    [InlineData("/settings/profile", "/settings/profile")]
    [InlineData("/u/3f2a9c1e-8b7d-4c6a-9e5f-1a2b3c4d5e6f/edit", "/u/*/edit")]
    [InlineData("/blog/2024/12/my-post", "/blog/*/*/my-post")]
    [InlineData("/level_1", "/level_1")]
    [InlineData("/", "/")]
    [InlineData("/orders/٣٣", "/orders/٣٣")]
    [InlineData("/orders/１２", "/orders/１２")]
    [InlineData("123\n", "123\n")]
    [InlineData("/abcdef123456/abcdef12345/deadbeefcafe", "/*/abcdef12345/deadbeefcafe")]
    [InlineData("/abcdefghijklm_-1/abcdefghijkl_-1/abcdefghijklmnop", "/*/abcdefghijkl_-1/abcdefghijklmnop")]
    [InlineData(null, "")]
    [InlineData("", "/")]
    [InlineData("?a=1", "/")]
    [InlineData("#x", "/")]
    public void RouteNameMasksIdentifiers(string? route, string expected) =>
        Assert.Equal(expected, DuckpanelClient.RouteName(route!));
}
