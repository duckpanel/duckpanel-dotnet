using System.Text.Json;
using Duckpanel;

Console.WriteLine(JsonSerializer.Serialize(new
{
    hello = new
    {
        sdk = Sdk.Name,
        version = Sdk.Version,
        contract = "1.2",
        capabilities = new[] { "device_info", "app_version", "dev_environment", "storage", "sync_storage", "gzip", "exceptions", "instances", "await_flush" },
        skips = new Dictionary<string, string>
        {
            ["C-PLAT-8"] = "Headless core has no shell lifecycle notifications.",
            ["C-PLAT-9"] = "Native clients have no browser page lifecycle.",
            ["C-PLAT-11"] = "Core supports manual capture only. Automatic hooks require native tests."
        }
    }
}));

static void Warn(string warning) => Console.WriteLine(JsonSerializer.Serialize(new { warning }));

static DuckpanelOptions Options(JsonElement input)
{
    var options = new DuckpanelOptions
    {
        StorageDirectory = Environment.GetEnvironmentVariable("DUCKPANEL_CONFORMANCE_STATE_DIR"),
        Logger = Warn
    };
    foreach (var property in input.EnumerateObject())
    {
        switch (property.Name)
        {
            case "endpoint": options.Endpoint = property.Value.GetString(); break;
            case "flush_at": options.FlushAt = property.Value.GetInt32(); break;
            case "flush_interval_ms": options.FlushInterval = TimeSpan.FromMilliseconds(property.Value.GetDouble()); break;
            case "max_queued_events": options.MaxQueuedEvents = property.Value.GetInt32(); break;
            case "ttl": options.Ttl = property.Value; break;
            case "opt_out_by_default": options.OptOutByDefault = property.Value.GetBoolean(); break;
            case "app_version": options.AppVersion = property.Value.GetString(); break;
            case "release": options.Release = property.Value.GetString(); break;
            case "environment": options.Environment = property.Value.GetString()!; break;
            case "capture_errors": options.CaptureErrors = property.Value.GetBoolean(); break;
        }
    }
    return options;
}

static async Task<object?> Execute(string cmd, JsonElement input)
{
    string Text(string key) => input.GetProperty(key).GetString()!;
    switch (cmd)
    {
        case "endpoint":
            input.TryGetProperty("endpoint", out var endpoint);
            return DuckpanelClient.ResolveEndpoint(endpoint.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                JsonValueKind.String => endpoint.GetString(),
                _ => endpoint
            }, Warn);
        case "init":
            DuckpanelClient.Init(Text("key"), Options(input.GetProperty("options")));
            return null;
        case "ttl_days":
            return Ttl.Parse(input.GetProperty("ttl"))?.DaysAt(
                DateTimeOffset.FromUnixTimeMilliseconds(input.GetProperty("time_ms").GetInt64()));
        case "close":
            if (DuckpanelClient.GetDefault(_ => { }) is { } active) await active.DisposeAsync();
            return null;
    }

    var client = DuckpanelClient.GetDefault(Warn);
    if (client == null) return null;
    input.TryGetProperty("props", out var props);
    switch (cmd)
    {
        case "track":
            client.Track(Text("event"), props.ValueKind == JsonValueKind.Undefined ? null : props,
                input.TryGetProperty("options", out var options) && options.TryGetProperty("ttl", out var ttl) ? ttl : null);
            break;
        case "identify": client.Identify(Text("user_id")); break;
        case "set": client.SetUserProperties(props); break;
        case "set_once": client.SetOnce(props); break;
        case "add":
            foreach (var property in props.EnumerateObject()) client.Increment(property.Name, property.Value.GetDouble());
            break;
        case "register": client.Register(props); break;
        case "reset": client.Reset(); break;
        case "opt_out": client.OptOut(); break;
        case "opt_in": client.OptIn(); break;
        case "has_opted_out": return client.HasOptedOut();
        case "capture_error":
            client.CaptureError(new Exception(Text("message")), input.TryGetProperty("context", out var context) ? context : null);
            break;
        case "background":
        case "flush": await client.FlushAsync(); break;
        default: throw new ArgumentException("Unknown command " + cmd);
    }
    return null;
}

while (Console.ReadLine() is string line)
{
    var input = JsonSerializer.Deserialize<JsonElement>(line);
    var id = input.GetProperty("id").GetInt32();
    var cmd = input.GetProperty("cmd").GetString()!;
    try
    {
        var value = await Execute(cmd, input);
        Console.WriteLine(JsonSerializer.Serialize(new { id, ok = true, value }));
    }
    catch (Exception error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { id, ok = false, error = error.Message }));
    }
    if (cmd == "close") break;
}
