using System;
using System.Collections.Generic;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;
using JsonArray = System.Collections.Generic.List<object?>;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

namespace Duckpanel;

public sealed partial class DuckpanelClient
{
    private readonly bool captureErrors;
    private readonly Func<IDictionary<string, object?>, IDictionary<string, object?>?>? beforeSend;
    private readonly ErrorLimiter limiter = new();
    private bool capturing;

    internal bool ErrorsEnabled => captureErrors;
    internal bool ConsoleEnabled { get; }

    public void CaptureError(Exception error, object? context = null) =>
        Capture(() =>
        {
            if (error == null) Warn("duckpanel: missing exception");
            else Report(error.GetType().Name, error.Message, ExceptionFrames(error, out var modules), true, context, modules: modules);
        });

    internal void CaptureUnhandled(Exception error, bool fatal) =>
        Capture(() =>
        {
            if (error is OperationCanceledException ||
                error is AggregateException aggregate &&
                aggregate.Flatten().InnerExceptions.All(e => e is OperationCanceledException)) return;

            Report(error.GetType().Name, error.Message, ExceptionFrames(error, out var modules), false, null, fatal, modules);
        });

    internal void CaptureLog(string type, string message, JsonArray frames, bool handled) =>
        Capture(() => Report(type, message, frames, handled, null));

    private void Capture(Action report)
    {
        if (!captureErrors || (Thread.CurrentThread == owner && capturing)) return;
        Persist(() =>
        {
            if (optedOut) return;
            capturing = true;
            try
            {
                report();
            }
            catch (Exception) { Warn("duckpanel: cannot capture error"); }
            finally { capturing = false; }
        });
    }

    private static JsonArray ExceptionFrames(Exception error, out JsonArray modules)
    {
        modules = new JsonArray();
        var indices = new Dictionary<System.Reflection.Module, int>();
        var frames = new JsonArray();
        foreach (var frame in new StackTrace(error, true).GetFrames().Take(100))
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            var ns = type?.Namespace ?? "";
            var fields = new JsonObject
            {
                ["function"] = Cut(method == null ? "unknown" : type?.FullName + "." + method.Name),
                ["in_app"] = ns != "System" && !ns.StartsWith("System.", StringComparison.Ordinal)
                    && type?.Assembly != typeof(DuckpanelClient).Assembly
            };
            var file = frame.GetFileName();
            if (!string.IsNullOrEmpty(file))
            {
                fields["file"] = Cut(file!);
                int line = frame.GetFileLineNumber();
                int column = frame.GetFileColumnNumber();
                if (line > 0) fields["line"] = line;
                if (column > 0) fields["column"] = column - 1;
            }
            else if (method != null && frame.GetILOffset() is int il && il >= 0)
            {
                try
                {
                    int token = method.MetadataToken;
                    var module = method.Module;
                    if (!indices.TryGetValue(module, out int index))
                    {
                        index = modules.Count;
                        modules.Add(ModuleInfo.GetValue(module, DescribeModule));
                        indices.Add(module, index);
                    }
                    fields["kind"] = "dotnet";
                    fields["module"] = (long)index;
                    fields["token"] = token;
                    fields["il"] = il;
                }
                catch (InvalidOperationException) { } // Dynamic methods can lack metadata tokens.
                catch (NotSupportedException) { }
            }
            frames.Add(fields);
        }
        return frames;
    }

    private JsonArray Crumbs()
    {
        var crumbs = new JsonArray();
        foreach (var item in trail)
        {
            var crumb = new JsonObject { ["t"] = item.Time, ["kind"] = item.Data == null ? "screen" : "event", ["message"] = item.Name };
            if (item.Data is JsonValue crumbData) crumb["data"] = Json.Read(crumbData.GetRawText());
            FitCrumb(crumb);
            crumbs.Add(crumb);
        }
        return crumbs;
    }

    private void Report(string type, string message, JsonArray frames, bool handled, object? context,
        bool fatal = false, JsonArray? modules = null, string mechanism = "exception", long? eventTime = null, JsonObject? previous = null,
        bool probable = false, bool previousRun = false)
    {
        var report = new JsonObject
        {
            ["$error_type"] = Cut(type),
            ["$error_message"] = Cut(message, 8192),
            ["$handled"] = handled,
            ["$fatal"] = fatal,
            ["$mechanism"] = mechanism,
            ["$frames"] = frames,
            ["$trail"] = previous?.GetValueOrDefault("$trail") as JsonArray ?? (previousRun ? new JsonArray() : Crumbs()),
            ["$repeats"] = 0
        };
        if (probable) report["$probable"] = true;
        if (modules != null) report["$modules"] = modules;
        if (!previousRun && screenName != null) report["$screen_name"] = screenName;
        if (!previousRun && !string.IsNullOrEmpty(release)) report["$release"] = Cut(release!);
        if (!previousRun) report["$environment"] = Cut(environment);
        if (previous != null)
            foreach (var field in new[] { "$screen_name", "$release", "$environment", "$session_id" })
                if (previous.GetValueOrDefault(field) is string value) report[field] = value;
        if (context != null && Properties(context) is JsonValue data)
            report["$context"] = Json.Read(data.GetRawText());

        Normalize(report);
        if (beforeSend != null)
        {
            TrimReport(report);
            var edited = beforeSend((JsonObject)Json.Read(Json.Write(report))!);
            if (edited == null) return;
            bool dropped = false;
            CopyValue(edited, 0, out var copy, ref dropped);
            if (dropped) Warn("duckpanel: unsupported BeforeSend value removed");
            report = (JsonObject)copy!;
            Normalize(report);
        }

        var now = utcNow();
        long time = now.ToUnixTimeMilliseconds();
        var top = ArrayField(report, "$frames").OfType<JsonObject>().FirstOrDefault(f => f.GetValueOrDefault("in_app") is true);
        var key = Json.Write(new[] { report.GetValueOrDefault("$error_type"), report.GetValueOrDefault("$error_message"),
            top?.GetValueOrDefault("function"), top?.GetValueOrDefault("file"), top?.GetValueOrDefault("line") });
        if (limiter.Admit(key, time) is not int repeats) return;
        report["$repeats"] = repeats;
        var nextSession = now - lastEvent > TimeSpan.FromMinutes(30) ? Guid.NewGuid().ToString() : session;
        foreach (var pair in automatic) report[pair.Key] = (string)pair.Value;
        if (previousRun)
        {
            foreach (var field in new[] { "$app_version", "$session_id" })
                if (previous?.GetValueOrDefault(field) is string value) report[field] = value;
                else report.Remove(field);
        }
        else report["$session_id"] = previous?.GetValueOrDefault("$session_id") as string ?? nextSession;
        if (mechanism != "exception") report["$mechanism"] = mechanism;
        report.Remove("$groups");
        if (previousRun)
        {
            if (previous?.GetValueOrDefault("$groups") is JsonObject { Count: > 0 } groups) report["$groups"] = groups;
        }
        else if (state.Groups.Count > 0) report["$groups"] = state.Groups;
        report.Remove("$session_start");
        if (!previousRun) Mark(report, nextSession);
        var props = FitReport(report);
        session = nextSession;
        lastEvent = now;
        SubmitReport(Wire.Event("$error", eventTime ?? time, state.DistinctId, props, lifetime?.EventDays(now)));
        if (!previousRun) markedSession = nextSession;
        if (fatal && mechanism == "exception" && processId != null) markFatal = true;
    }

    private static string Cut(string text, int max = 1024)
    {
        var bytes = new byte[max];
        Encoding.UTF8.GetEncoder().Convert(text.AsSpan(), bytes, true, out _, out int used, out _);
        return Encoding.UTF8.GetString(bytes, 0, used);
    }

    private static int Size(object node) => Encoding.UTF8.GetByteCount(Json.Write(node));

    private static void FitCrumb(JsonObject crumb)
    {
        if (Size(crumb) <= 2048) return;
        crumb.Remove("data");
        for (int cap = 1024; Size(crumb) > 2048 && cap > 0; cap /= 2)
            crumb["message"] = Cut(crumb.GetValueOrDefault("message") as string ?? "", cap);
    }

    private static JsonArray ArrayField(JsonObject report, string name) =>
        report.GetValueOrDefault(name) as JsonArray ?? new JsonArray();

    private static bool CopyValue(object? input, int depth, out object? output, ref bool dropped)
    {
        output = null;
        if (depth <= 60)
        {
            switch (input)
            {
                case null or string or long or bool:
                case double d when double.IsFinite(d):
                    output = input;
                    return true;
                case IDictionary<string, object?> map:
                    var fields = new JsonObject();
                    foreach (var pair in map)
                        if (CopyValue(pair.Value, depth + 1, out var field, ref dropped))
                            fields[pair.Key] = field;
                    output = fields;
                    return true;
                case IList<object?> list:
                    var items = new JsonArray();
                    foreach (var value in list)
                        if (CopyValue(value, depth + 1, out var item, ref dropped))
                            items.Add(item);
                    output = items;
                    return true;
            }
        }
        dropped = true;
        return false;
    }

    private static void Normalize(JsonObject report)
    {
        foreach (var field in new[] { "$error_type", "$error_message", "$release", "$environment", "$debug_id", "$update_id" })
            if (report.GetValueOrDefault(field) is string value)
                report[field] = Cut(value, field == "$error_message" ? 8192 : 1024);
        var frames = ArrayField(report, "$frames");
        while (frames.Count > 100) frames.RemoveAt(frames.Count - 1);
        NormalizeModules(report);
        foreach (var frame in frames.OfType<JsonObject>())
            foreach (var field in new[] { "function", "file" })
                if (frame.GetValueOrDefault(field) is string value) frame[field] = Cut(value);
        var crumbs = ArrayField(report, "$trail");
        while (crumbs.Count > 100) crumbs.RemoveAt(0);
        foreach (var crumb in crumbs.OfType<JsonObject>()) FitCrumb(crumb);
    }

    private const int Budget = 65536;

    private static void TrimReport(JsonObject report)
    {
        // Leave nesting room for batch, events and event around the props.
        if (Wire.Snapshot(new { events = new[] { new { props = report } } }) == null)
            report.Remove("$context");
        var crumbs = ArrayField(report, "$trail");
        var frames = ArrayField(report, "$frames");
        int size = Size(report);
        // Removing an array item saves its serialized bytes and one separating comma.
        foreach (var list in new[] { crumbs, frames })
            while (size > Budget && list.Count > 0)
            {
                int index = list == crumbs ? 0 : list.Count - 1;
                size -= Size(list[index]!) + (list.Count > 1 ? 1 : 0);
                bool prune = list == frames && list[index] is JsonObject frame && frame.ContainsKey("module");
                list.RemoveAt(index);
                if (prune)
                {
                    NormalizeModules(report);
                    size = Size(report);
                }
            }
        if (size > Budget) report.Remove("$context");
    }

    private JsonValue FitReport(JsonObject report)
    {
        TrimReport(report);
        var snapshot = Wire.Snapshot(report)!.Value;
        if (Encoding.UTF8.GetByteCount(snapshot.GetRawText()) > Budget) throw new ArgumentException();
        if (state.Super.Count == 0) return snapshot;
        foreach (var pair in state.Super)
            if (Array.IndexOf(ReservedProperties, pair.Key) < 0 && !report.ContainsKey(pair.Key)) report[pair.Key] = pair.Value;
        var merged = Wire.Snapshot(report);
        return merged.HasValue && Encoding.UTF8.GetByteCount(merged.Value.GetRawText()) <= Budget
            ? merged.Value : snapshot;
    }
}
