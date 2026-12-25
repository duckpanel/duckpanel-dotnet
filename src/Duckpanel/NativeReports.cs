using System.Collections.Generic;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;
using JsonArray = System.Collections.Generic.List<object?>;

namespace Duckpanel;

internal sealed partial class NativeStack
{
    internal string? Signal { get; private set; }
    internal string? Message { get; private set; }
    internal int? Code { get; private set; }
    internal long? Time { get; private set; }
    internal string? Context { get; private set; }
    internal JsonArray Frames { get; } = new();
    internal JsonArray Modules { get; private set; } = new();
    internal bool Void { get; private set; }

    private static string Hex(string value)
    {
        if (!value.StartsWith("0x", StringComparison.Ordinal) || value.Length > 18) throw new FormatException();
        return "0x" + ulong.Parse(value.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture).ToString("x");
    }

    private static bool Flag(string value) => value switch
    {
        "0" => false,
        "1" => true,
        _ => throw new FormatException()
    };

    internal static NativeStack? Parse(string record, Func<string, long?>? inode = null, string appRoot = "/data/app/", int? previousPid = null, bool allowSample = true)
    {
        try
        {
            if (record.StartsWith("duckpanel-native 1\npid ", StringComparison.Ordinal))
                return ParseAndroid(Encoding.UTF8.GetBytes(record), inode, appRoot, previousPid, allowSample);
            if (record.Length > 262144) return null;
            using var lines = new StringReader(record);
            if (lines.ReadLine() != "duckpanel-native 1") return null;
            var stack = new NativeStack();
            string? line = lines.ReadLine();
            string Field(string prefix)
            {
                if (line == null || !line.StartsWith(prefix, StringComparison.Ordinal)) throw new FormatException();
                var value = line.Substring(prefix.Length);
                line = lines.ReadLine();
                return value;
            }
            if (line?.StartsWith("signal ", StringComparison.Ordinal) == true)
            {
                (stack.Signal, stack.Message) = Field("signal ") switch
                {
                    "11" => ("SIGSEGV", "Invalid memory access"),
                    "10" => ("SIGBUS", "Bus error"),
                    "4" => ("SIGILL", "Illegal instruction"),
                    "8" => ("SIGFPE", "Arithmetic exception"),
                    "5" => ("SIGTRAP", "Trace or breakpoint trap"),
                    "6" => ("SIGABRT", "Abort"),
                    "12" => ("SIGSYS", "Bad system call"),
                    _ => throw new FormatException()
                };
                stack.Code = int.Parse(Field("code "), CultureInfo.InvariantCulture);
                stack.Time = long.Parse(Field("time "), CultureInfo.InvariantCulture);
                if (stack.Time < 0) return null;
            }
            if (stack.Signal != null || line?.StartsWith("context ", StringComparison.Ordinal) == true)
            {
                int length = int.Parse(Field("context "), CultureInfo.InvariantCulture);
                if (line == null || length > 12288 || Encoding.UTF8.GetByteCount(line) != length) return null;
                if (length > 0)
                {
                    if (Json.Read(line) is not JsonObject) return null;
                    stack.Context = line;
                }
                line = lines.ReadLine();
                if (line == null && stack.Signal != null && record.EndsWith("\n", StringComparison.Ordinal)) return stack;
            }
            var images = new JsonArray();
            var app = new bool[2048];
            while (line != null && line != "end")
            {
                var parts = line.Split(new[] { ' ' }, line.StartsWith("module ", StringComparison.Ordinal) ? 7 : 3);
                switch (parts[0])
                {
                    case "frame":
                        stack.Frames.Add(new JsonObject
                        {
                            ["kind"] = "native",
                            ["addr"] = Hex(parts[1]),
                            ["module"] = long.Parse(parts[2], CultureInfo.InvariantCulture)
                        });
                        break;
                    case "text" when stack.Signal == null:
                        stack.Frames.Add(new JsonObject { ["in_app"] = Flag(parts[1]), ["function"] = parts[2] });
                        break;
                    case "module":
                        int index = int.Parse(parts[1], CultureInfo.InvariantCulture);
                        if (index < 0 || index >= app.Length || parts[3].Length != 32) return null;
                        while (images.Count <= index) images.Add(null);
                        if (images[index] != null) return null;
                        app[index] = Flag(parts[5]);
                        var name = Path.GetFileName(parts[6].Replace('\\', '/'));
                        if (name.Length == 0 || parts[4].IndexOfAny(new[] { '/', '\\' }) >= 0) return null;
                        images[index] = new JsonObject
                        {
                            ["base"] = Hex(parts[2]),
                            ["debug_id"] = Guid.ParseExact(parts[3], "N").ToString(),
                            ["arch"] = parts[4],
                            ["name"] = name
                        };
                        break;
                    default: return null;
                }
                if (stack.Frames.Count > 100) return null;
                line = lines.ReadLine();
            }
            if (line != "end") return null;
            line = lines.ReadLine();
            if (line != null && (line != "void" || lines.ReadLine() != null)) return null;
            stack.Void = line == "void";
            foreach (var item in stack.Frames)
            {
                if (item is not JsonObject frame || !frame.TryGetValue("module", out var value)) continue;
                if (value is not long i || i < 0 || i >= images.Count || images[(int)i] == null) return null;
                frame["in_app"] = app[i];
            }
            var report = new JsonObject { ["$frames"] = stack.Frames, ["$modules"] = images, ["$mechanism"] = "signal" };
            DuckpanelClient.NormalizeModules(report);
            stack.Modules = (JsonArray)report["$modules"]!;
            return stack;
        }
        catch (Exception) { return null; }
    }
}

public sealed partial class DuckpanelClient
{
    private readonly Func<string, long?>? inode;
    private readonly string appRoot;
    private Action<byte[]>? crashContext;

    internal void SetNativeCapture(Action<byte[]>? context, Func<string?>? sampler)
    {
        crashContext = context;
        nativeSampler = sampler;
    }

    private bool clearPrevious, clearHang, awaitingRecovery;

    private JsonObject NativeContext()
    {
        var context = new JsonObject { ["$session_id"] = session, ["$environment"] = Cut(environment), ["$trail"] = Crumbs() };
        if (state.Groups.Count > 0) context["$groups"] = state.Groups;
        if (screenName != null) context["$screen_name"] = screenName;
        if (!string.IsNullOrEmpty(release)) context["$release"] = Cut(release!);
        if (automatic.GetValueOrDefault("$app_version") is string version) context["$app_version"] = Cut(version);
        return context;
    }

    private void PushContext()
    {
        if (crashContext == null) return;
        try
        {
            var context = NativeContext();
            var crumbs = (JsonArray)context["$trail"]!;
            int size = Size(context);
            while (size > 12288 && crumbs.Count > 0)
            {
                size -= Size(crumbs[0]!) + (crumbs.Count > 1 ? 1 : 0);
                crumbs.RemoveAt(0);
            }
            crashContext(Encoding.UTF8.GetBytes(Json.Write(context)));
        }
        catch (Exception) { Warn("duckpanel: cannot update crash context"); }
    }

    private void DeleteNative(string file)
    {
        try { File.Delete(storage.FilePath(file)); }
        catch (Exception) { Warn("duckpanel: cannot delete platform record"); }
    }

    private void ClearNative()
    {
        hang = null;
        markFatal = false;
        if (processId != null) DeleteNative("crash-mark");
        DeleteNative("run.json");
        DeleteNative("run.json.tmp");
        DeleteNative("native.prev");
        DeleteNative("hang.json");
        DeleteNative("hang.json.tmp");
        try
        {
            var path = storage.FilePath("native.crash");
            if (File.Exists(path)) File.Open(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite).Dispose();
            crashContext?.Invoke(Array.Empty<byte>());
        }
        catch (Exception) { Warn("duckpanel: cannot clear crash context"); }
    }

    private NativeStack? ReadPrevious(int? previousPid)
    {
        try
        {
            var info = new FileInfo(storage.FilePath("native.prev"));
            return info.Exists && info.Length <= NativeStack.AndroidLimit
                ? NativeStack.ReadRecord(File.ReadAllBytes(info.FullName), inode, appRoot, previousPid) : null;
        }
        catch (Exception) { return null; }
    }

    private string? ReadNative(string file, int limit = 524288)
    {
        try
        {
            var info = new FileInfo(storage.FilePath(file));
            return info.Exists && info.Length <= limit ? File.ReadAllText(info.FullName, new UTF8Encoding(false, true)) : null;
        }
        catch (Exception) { return null; }
    }

    internal void RecoverNative() => Persist(() =>
    {
        awaitingRecovery = false;
        recoveryStarted = true;
        if (optedOut || !captureErrors)
        {
            ClearNative();
            return;
        }
        var previous = processId != null ? ReadPreviousRun() : null;
        SaveCurrentRun();
        clearPrevious = clearHang = true;
        capturing = true;
        try
        {
            int? previousPid = processId == null ? null : previous?.Pid ?? 0;
            var crash = ReadPrevious(previousPid);
            if (crash is not { Signal: not null, Void: false } && previous is { } last &&
                ReadNative("crash-mark") == last.Pid.ToString(CultureInfo.InvariantCulture)) return;
            var exit = previous is { } run ? ReadExit(run.Pid, run.Start) : null;
            crash = NativeStack.ResolveTombstone(crash, exit);
            if (crash is { Signal: not null, Void: false })
            {
                var context = crash.Context == null ? new JsonObject() : (JsonObject)Json.Read(crash.Context)!;
                if (previous is { } savedRun)
                    foreach (var field in savedRun.Identity)
                        if (field.Key == "$groups" ? context.GetValueOrDefault(field.Key) is not JsonObject
                            : context.GetValueOrDefault(field.Key) is not string) context[field.Key] = field.Value;
                Report(crash.Signal, crash.Message!, crash.Frames, false, null, true, crash.Modules, "signal",
                    crash.Time, context, previousRun: true);
            }
            else if (!ReportExit(exit, previous?.Identity) && ReadNative("hang.json", NativeStack.AndroidLimit) is string saved)
                RecoverHang(saved, previousPid);
        }
        finally
        {
            capturing = false;
            PushContext();
        }
    });
}
