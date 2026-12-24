using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Duckpanel.Tests;

public class JsonTests
{
    private enum Difficulty { Easy, Hard }

    [Flags]
    private enum Options { A = 1, B = 2 }

    [Theory]
    [InlineData(Difficulty.Hard, "Hard")]
    [InlineData(Options.A | Options.B, "A, B")]
    [InlineData((Difficulty)42, "42")]
    public void WritesEnumAsString(object value, string expected)
    {
        Assert.Equal(JsonSerializer.Serialize(expected), Json.Write(value));
    }

    [Fact]
    public void WritesNestedEnumProperty()
    {
        var properties = new { settings = new Dictionary<string, object> { ["difficulty"] = Difficulty.Hard } };
        Assert.Equal("""{"settings":{"difficulty":"Hard"}}""", Json.Write(properties));
    }

    [Theory]
    [InlineData("\"\\u")]
    [InlineData("\"\\u1")]
    [InlineData("\"\\u12")]
    [InlineData("\"\\u123")]
    [InlineData("\"\\u123\"")]
    [InlineData("\"\\u12xz\"")]
    [InlineData("\"\\u123\0\"")]
    public void RejectsMalformedUnicodeEscapes(string json)
    {
        Assert.Throws<FormatException>(() => Json.Read(json));
    }

    [Fact]
    public void RoundTripsStringsAndNumbers()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            var random = new Random(42);
            for (int i = 0; i < 500; i++)
            {
                var text = "\0\n\t\"\\\u2028\u2029\ud800x\udfff😀" +
                    new string(Enumerable.Range(0, 32).Select(_ => (char)random.Next(65536)).ToArray());
                var number = random.NextDouble() * 1e100;
                var json = Json.Write(new { text, number });
                Assert.Contains(@"\u2028\u2029", json);
                Assert.Equal(json, Json.Write(Json.Read(json)));
                using var doc = JsonDocument.Parse(json);
                Assert.Equal(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)), doc.RootElement.GetProperty("text").GetString());
                Assert.Equal(number, doc.RootElement.GetProperty("number").GetDouble());
            }
            foreach (var n in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
                Assert.Throws<ArgumentException>(() => Json.Write(n));
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public void NestedStateSurvivesRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new Storage("test", dir.FullName, Assert.Fail);
            var state = new DeliveryState();
            var props = Wire.Snapshot(new { nested = new object?[] { null, new { flag = true } } })!.Value;
            state.Pending.Enqueue(Wire.Event("a", 1, "id", props));
            state.Build(1);
            state.Pending.Enqueue(Wire.Event("b", 2, "id", props));
            storage.Save(state);
            var loaded = storage.Load();
            Assert.Equal(state.Outbox.Single().Body, loaded.Outbox.Single().Body);
            Assert.Equal(state.Pending.Single().GetRawText(), loaded.Pending.Single().GetRawText());
        }
        finally { dir.Delete(true); }
    }
}
