namespace Duckpanel;

internal static class Sdk
{
    internal const string Name = "dotnet";
    internal static readonly string Version = typeof(Sdk).Assembly.GetName().Version!.ToString(3);
}
