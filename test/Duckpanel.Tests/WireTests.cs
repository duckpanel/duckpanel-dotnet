using System.Text.Json;
using System.Text.Json.Nodes;

namespace Duckpanel.Tests;

public class WireTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../../../");
    private static readonly string Fixtures = Environment.GetEnvironmentVariable("DUCKPANEL_CONTRACT") is { Length: > 0 } contract
        ? Path.Combine(contract, "fixtures")
        : Path.Combine(Root, ".cache",
            "sdk-contract-" + File.ReadAllText(Path.Combine(Root, "CONTRACT_VERSION")).Trim(), "fixtures");

    [Fact]
    public void TimingIsReservedForSdkUse()
    {
        var props = new Dictionary<string, object?> { ["$name"] = "load", ["$duration_ms"] = 12 };
        Check(false, "$timing", props);
        var item = Wire.Event("$timing", 1, "id", props);
        Assert.Equal("$timing", JsonNode.Parse(Json.Write(item))!["event"]!.GetValue<string>());
    }

    [Fact]
    public void BuildsContractRequests()
    {
        var files = Directory.GetFiles(Path.Combine(Fixtures, "requests"), "*.json");
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var body = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal(Wire.Path("test"), body["_url"]!.GetValue<string>());
            foreach (var key in body.Select(pair => pair.Key).Where(key => key.StartsWith('_')).ToArray())
                body.Remove(key);
            var sdk = body["sdk"]!;
            sdk["name"] = Sdk.Name;
            sdk["version"] = Sdk.Version;
            var events = body["events"]!.AsArray().Select(e => Wire.Event(
                (string)e!["event"]!, (long)e["time"]!, (string)e["distinct_id"]!,
                e["props"].Deserialize<JsonElement>(), (int?)e["ttl_days"])).ToArray();
            var actual = Wire.Batch(Guid.Parse((string)body["batch_id"]!), events, (int?)sdk["dropped"] ?? 0);
            Assert.Equal(body.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }), actual);
            Assert.True(JsonNode.DeepEquals(body, JsonNode.Parse(actual)), file);
        }
        Assert.Equal("/v1/batch?key=a%26b", Wire.Path("a&b"));
    }

    private static void Check(bool valid, string name, object props)
    {
        var warnings = new List<string>();
        var result = Validation.Track(name, props, warnings.Add);
        Assert.Equal(valid, result.HasValue);
        if (valid) Assert.Empty(warnings);
        else Assert.StartsWith("duckpanel: ", Assert.Single(warnings));
    }

    [Fact]
    public void CountsUnicodeAndProperties()
    {
        var name = string.Concat(Enumerable.Repeat("😀", 255));
        var props = Enumerable.Range(0, 255).ToDictionary(i => i.ToString(), i => i);
        Check(true, name, props);
        Check(false, name + "a", props);
        Check(false, "", props);
        Check(false, "$error", props);
        props.Add("extra", 1);
        Check(false, name, props);
    }

    [Fact]
    public void MeasuresSerializedValues()
    {
        var text = new string('é', 4095);
        Check(true, "open", new { text, other = text });
        Check(false, "open", new { text = text + "x" });
        var nested = new[] { new { items = new[] { 1 } } };
        Check(true, "open", new { nested });
        Check(false, "open", new { wrapper = new { nested } });
        foreach (var number in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Check(false, "open", new { number });
    }

    [Fact]
    public void UsesUtcCalendarEvenAcrossDateBoundary()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
        var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, "ttl-cases.json")))!.AsArray();
        Assert.Equal(8, cases.Count);
        foreach (var item in cases)
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds((long)item!["time_ms"]!);
            foreach (var time in new[] { utc, TimeZoneInfo.ConvertTime(utc, zone), utc.ToOffset(TimeSpan.FromHours(-8)) })
            {
                var ttl = item["ttl"].Deserialize<JsonElement>();
                var days = (int)item["days"]!;
                var parts = Ttl.Parse(ttl)!;
                Assert.Equal(days, parts.DaysAt(time));
                Assert.Equal((int?)item["event_days"] ?? days, parts.EventDays(time));
                var warnings = new List<string>();
                var accepted = Ttl.Validate(ttl, time, warnings.Add);
                Assert.Equal((bool?)item["init_valid"] ?? true, accepted != null);
                Assert.Equal(accepted == null ? 1 : 0, warnings.Count);
            }
        }
    }

    [Fact]
    public void WarnsOncePerInvalidLifetime()
    {
        var warnings = new List<string>();
        var now = DateTimeOffset.UnixEpoch;
        foreach (var value in new object[] { 1, "1", new { }, new { days = 0 }, new { days = 3651 },
            new { days = -1 }, new { days = 1.5 }, new { days = double.NaN }, new { days = true }, new { days = 1, weeks = (int?)null },
            new { days = 1, years = 1 }, new { months = int.MaxValue }, JsonSerializer.SerializeToElement<object?>(null) })
        {
            Assert.Null(Ttl.Validate(value, now, warnings.Add));
            Assert.Equal("duckpanel: ttl must be { months, weeks, days } in whole numbers, adding up to 1 to 3650 days; ignored", Assert.Single(warnings));
            warnings.Clear();
        }
        Assert.Null(Ttl.Validate(null, now, warnings.Add));
        foreach (var days in new[] { 1, 3650 })
            Assert.Equal(days, Ttl.Validate(new { days }, now, warnings.Add)!.EventDays(now));
        Assert.Empty(warnings);
    }
}
