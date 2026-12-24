using System.Text.Json;
using Duckpanel;

Console.WriteLine(JsonSerializer.Serialize(new
{
    hello = new
    {
        sdk = Sdk.Name,
        version = Sdk.Version,
        contract = "1.3",
        capabilities = new[] { "device_info", "app_version", "dev_environment", "storage", "sync_storage", "gzip", "exceptions", "instances", "await_flush", "network", "app_start", "screen_load", "hangs", "frames" },
        skips = new Dictionary<string, string>
        {
            ["C-PLAT-8"] = "Headless core has no shell lifecycle notifications.",
            ["C-PLAT-9"] = "Native clients have no browser page lifecycle.",
            ["C-PLAT-11"] = "Core supports manual capture only. Automatic hooks require native tests."
        }
    }
}));

static void Warn(string warning) => Console.WriteLine(JsonSerializer.Serialize(new { warning }));

double clock = 0;

DuckpanelOptions Options(JsonElement input)
{
    var options = new DuckpanelOptions
    {
        StorageDirectory = Environment.GetEnvironmentVariable("DUCKPANEL_CONFORMANCE_STATE_DIR"),
        MonotonicClock = () => Volatile.Read(ref clock),
        Logger = Warn
    };
    foreach (var property in input.EnumerateObject())
    {
        switch (property.Name)
        {
            case "network_name" when property.Value.ValueEquals("test"):
                options.NetworkName = (url, _, name) =>
                    url.Contains("/drop/") ? null : url.Contains("/rename/") ? "renamed" : name;
                break;
            case "performance":
                foreach (var flag in property.Value.EnumerateObject())
                {
                    bool enabled = flag.Value.ValueKind != JsonValueKind.False;
                    switch (flag.Name)
                    {
                        case "app_start": options.Performance.AppStart = enabled; break;
                        case "screen_load": options.Performance.ScreenLoad = enabled; break;
                        case "hangs": options.Performance.Hangs = enabled; break;
                        case "frames": options.Performance.Frames = enabled; break;
                        case "network": options.Performance.Network = enabled; break;
                    }
                }
                break;
            case "hang_threshold_ms":
                options.HangThresholdMs = property.Value.ValueKind == JsonValueKind.Number
                    ? property.Value.GetDouble() : double.NaN;
                break;
            case "performance_sample_rate":
                options.PerformanceSampleRate = property.Value.ValueKind == JsonValueKind.Number
                    ? property.Value.GetDouble() : double.NaN;
                break;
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

async Task<object?> Execute(string cmd, JsonElement input)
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
        case "endpoint_name": return DuckpanelClient.EndpointName(Text("url"));
        case "route_name": return DuckpanelClient.RouteName(Text("route"));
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
        case "clock":
            Volatile.Write(ref clock, clock + input.GetProperty("advance_ms").GetDouble());
            await client.CheckDueAsync();
            break;
        case "perf_start":
            client.RecordAppStart(input.GetProperty("duration_ms").GetDouble(), Text("kind"));
            await client.CheckDueAsync();
            break;
        case "perf_screen":
            client.RecordScreenLoad(input.GetProperty("duration_ms").GetDouble());
            await client.CheckDueAsync();
            break;
        case "perf_frames":
            foreach (var duration in input.GetProperty("durations_ms").EnumerateArray())
                client.RecordFrame(duration.GetDouble());
            await client.CheckDueAsync();
            break;
        case "perf_hang":
            client.RecordHang(input.GetProperty("duration_ms").GetDouble());
            await client.CheckDueAsync();
            break;
        case "perf_calls":
            foreach (var call in input.GetProperty("calls").EnumerateArray())
                client.MeasureCall(call.GetProperty("url").GetString()!, call.GetProperty("method").GetString()!,
                    call.GetProperty("duration_ms").GetDouble(),
                    call.TryGetProperty("status", out var status) ? status.GetInt32() : null);
            await client.CheckDueAsync();
            break;
        case "screen":
            client.Screen(Text("name"));
            await client.CheckDueAsync();
            break;
        case "route":
            client.Screen(DuckpanelClient.RouteName(Text("path")));
            await client.CheckDueAsync();
            break;
        case "time":
            client.Time(Text("name"));
            await client.CheckDueAsync();
            break;
        case "time_end": client.TimeEnd(Text("name"), props.ValueKind == JsonValueKind.Undefined ? null : props); break;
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
            var error = new Exception(Text("message"));
            if (input.TryGetProperty("unhandled", out var unhandled) && unhandled.ValueKind == JsonValueKind.True)
                client.CaptureUnhandled(error, fatal: false);
            else
                client.CaptureError(error, input.TryGetProperty("context", out var context) ? context : null);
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
