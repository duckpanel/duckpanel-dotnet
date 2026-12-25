using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Duckpanel;

bool native = Native.Available();
var capabilities = new List<string> { "device_info", "app_version", "dev_environment", "storage", "sync_storage", "gzip", "exceptions", "instances", "await_flush", "network", "app_start", "screen_load", "hangs", "exit_reasons", "frames", "screenshot", "logs", "previous_run", "release_on_events", "session_start", "screen_on_events", "groups" };
if (native) capabilities.AddRange(["native_frames", "hang_errors"]);

Console.WriteLine(JsonSerializer.Serialize(new
{
    hello = new
    {
        sdk = Sdk.Name,
        version = Sdk.Version,
        contract = "1.3",
        capabilities,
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
bool noCapture = false;
Action<ScreenshotRequest> screenshot = request => request.Complete(null);

static Action<ScreenshotRequest> ScreenshotSource(JsonElement input)
{
    if (!input.TryGetProperty("screenshot", out var picture) || picture.ValueKind == JsonValueKind.Null)
        return request => request.Complete(null);

    bool unavailable = input.TryGetProperty("masking", out var masking) && masking.ValueEquals("unavailable");
    int bytes = picture.GetProperty("bytes").GetInt32();
    int retry = picture.TryGetProperty("reencoded_bytes", out var smaller) ? smaller.GetInt32() : bytes;
    string type = "image/" + picture.GetProperty("format").GetString();
    return request =>
    {
        if (request.Mask && unavailable) request.Complete(null);
        else request.Complete(DuckpanelClient.FitScreenshot(step => new byte[step == 0 ? bytes : retry]), type);
    };
}

static bool TestAttachment(AttachmentInfo info)
{
    if (info.Kind == "screenshot") return false;
    info.Lines = [JsonSerializer.Serialize(new
    {
        kind = info.Kind,
        screen_name = info.ScreenName,
        error_type = info.ErrorType,
        handled = info.Handled,
        fatal = info.Fatal,
        count = info.Lines!.Count
    })];
    return true;
}

string ExitPath() => Path.Combine(Environment.GetEnvironmentVariable("DUCKPANEL_CONFORMANCE_STATE_DIR")!, "adapter-exit");

ExitRecord? LastExit(int pid, long start)
{
    var path = ExitPath();
    if (!File.Exists(path)) return null;
    var lines = File.ReadAllLines(path);
    var reason = lines[0];
    return new ExitRecord
    {
        Reason = reason switch { "anr" => 6, "oom" or "oom_probable" => 3, "exit" => 4, _ => 0 },
        Importance = 100,
        Probable = reason == "oom_probable",
        Time = lines.Length > 1 ? long.Parse(lines[1]) : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    };
}

DuckpanelOptions Options(JsonElement input)
{
    var options = new DuckpanelOptions
    {
        StorageDirectory = Environment.GetEnvironmentVariable("DUCKPANEL_CONFORMANCE_STATE_DIR"),
        MonotonicClock = () => Volatile.Read(ref clock),
        ScreenshotSource = request => Volatile.Read(ref screenshot)(request),
        NoCaptureShown = () => Volatile.Read(ref noCapture),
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
            case "hang_error_ms" when native:
                options.HangErrorMs = property.Value.ValueKind == JsonValueKind.Number
                    ? property.Value.GetDouble() : double.NaN;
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
            case "attach_screenshot": options.AttachScreenshot = property.Value.GetBoolean(); break;
            case "attach_logs": options.AttachLogs = property.Value.GetBoolean(); break;
            case "attach_on" when property.Value.ValueEquals("all"): options.AttachOn = AttachOn.All; break;
            case "no_screenshot_on": options.NoScreenshotOn = property.Value.Deserialize<string[]>(); break;
            case "mask": options.Mask = property.Value.GetBoolean(); break;
            case "before_attachment" when property.Value.ValueEquals("test"): options.BeforeAttachment = TestAttachment; break;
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
            var options = Options(input.GetProperty("options"));
            if (DuckpanelClient.GetDefault(_ => { }) == null)
            {
                options.ProcessId = Environment.ProcessId;
                options.ExitRecord = LastExit;
                if (native) Native.Configure(options);
            }
            DuckpanelClient? initialized = null;
            try
            {
                initialized = DuckpanelClient.Init(Text("key"), options);
            }
            finally
            {
                if (options.ProcessId != null)
                {
                    if (initialized != null)
                    {
                        initialized.RecoverNative();
                        // Expire the simulated record even when consent prevented a read.
                        if (options.StorageDirectory != null) File.Delete(ExitPath());
                    }
                    else if (options.NativeSampler != null) Native.dp_uninstall();
                }
            }
            return null;
        case "page":
        case "click": throw new InvalidOperationException("unsupported");
        case "endpoint_name": return DuckpanelClient.EndpointName(Text("url"));
        case "route_name": return DuckpanelClient.RouteName(Text("route"));
        case "ttl_days":
            return Ttl.Parse(input.GetProperty("ttl"))?.DaysAt(
                DateTimeOffset.FromUnixTimeMilliseconds(input.GetProperty("time_ms").GetInt64()));
        case "close":
            if (DuckpanelClient.GetDefault(_ => { }) is { } active) await active.DisposeAsync();
            if (native) Native.dp_uninstall();
            return null;
    }

    var client = DuckpanelClient.GetDefault(Warn);
    if (client == null) return null;
    input.TryGetProperty("props", out var props);
    switch (cmd)
    {
        case "attachment_source":
            Volatile.Write(ref screenshot, ScreenshotSource(input));
            if (input.TryGetProperty("log", out var log) && !client.HasOptedOut())
                foreach (var entry in log.EnumerateArray()) client.RecordLog(entry.GetString()!);
            break;
        case "mark_no_capture":
            Volatile.Write(ref noCapture, input.GetProperty("on").GetBoolean());
            break;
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
        case "last_exit":
            File.WriteAllText(ExitPath(), $"{Text("reason")}\n{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            break;
        case "perf_hang":
            var ms = input.GetProperty("duration_ms").GetDouble();
            if (native && client.CanSample && ms >= client.HangErrorMs &&
                !System.Diagnostics.Debugger.IsAttached && Native.SampleBlocked(client) is string record)
                client.SaveHang(record);
            if (!native || !input.TryGetProperty("recovers", out var recovers) || recovers.ValueKind != JsonValueKind.False)
                client.RecordHang(ms);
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
        case "group":
            client.Group(Text("type"), input.GetProperty("group_id").GetString(),
                props.ValueKind == JsonValueKind.Undefined ? null : props);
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
        case "crash" when native:
            client.SaveAndFlush();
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
        if (cmd == "crash" && native)
        {
            Console.Out.Flush();
            Native.strlen(IntPtr.Zero);
        }
    }
    catch (Exception error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { id, ok = false, error = error.Message }));
    }
    if (cmd == "close") break;
}

static class Native
{
    private const string Library = "libduckpanel.dylib";

    [DllImport(Library)] private static extern int dp_install(string path);
    [DllImport(Library)] internal static extern void dp_uninstall();
    [DllImport(Library)] private static extern void dp_set_context(byte[] context, int length);
    [DllImport(Library)] private static extern void dp_set_main();
    [DllImport(Library)] private static extern int dp_sample_main([Out] byte[] buffer, int capacity);
    [DllImport("libc")] internal static extern nuint strlen(IntPtr value);

    internal static bool Available()
    {
        try
        {
            if (!OperatingSystem.IsMacOS() ||
                !NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Library), out var handle)) return false;
            string[] exports = [nameof(dp_install), nameof(dp_uninstall), nameof(dp_set_context),
                nameof(dp_set_main), nameof(dp_sample_main)];
            return exports.All(name => NativeLibrary.TryGetExport(handle, name, out _));
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static void Configure(DuckpanelOptions options)
    {
        options.NativeSampler = () =>
        {
            var buffer = new byte[65536];
            int length = dp_sample_main(buffer, buffer.Length);
            return length > 0 ? Encoding.UTF8.GetString(buffer, 0, length) : null;
        };
        if (options.StorageDirectory is not string directory) return;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "native.crash");
        if (new FileInfo(path) is { Exists: true, Length: > 0 })
            File.Move(path, Path.Combine(directory, "native.prev"), true);
        if (dp_install(path) == 1)
            options.CrashContext = context => dp_set_context(context, context.Length);
    }

    internal static string? SampleBlocked(DuckpanelClient client)
    {
        using var blocked = new SemaphoreSlim(0);
        var helper = new Thread(() =>
        {
            dp_set_main();
            blocked.Wait();
        });
        helper.Start();
        try
        {
            SpinWait.SpinUntil(() => helper.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
            return client.SampleMain();
        }
        finally
        {
            blocked.Release();
            helper.Join();
        }
    }
}
