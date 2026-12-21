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
}
