using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;
using JsonArray = System.Collections.Generic.List<object?>;

namespace Duckpanel;

internal sealed class ExitRecord
{
    internal int Reason { get; set; }
    internal string? Description { get; set; }
    internal long Time { get; set; }
    internal int Importance { get; set; }
    internal byte[]? Trace { get; set; }
    internal bool Probable { get; set; }

    internal static bool Matches(int previousPid, long start, string process, int pid, long time, string name) =>
        pid == previousPid && time >= start && name == process;

    internal JsonArray MainFrames()
    {
        var frames = new JsonArray();
        if (Trace == null) return frames;
        using var lines = new StringReader(Encoding.UTF8.GetString(Trace, 0, Math.Min(Trace.Length, 512 * 1024)));
        bool main = false;
        while (frames.Count < 100 && lines.ReadLine() is string raw)
        {
            string line = raw.Trim();
            if (line.StartsWith("\"", StringComparison.Ordinal))
            {
                if (main) break;
                main = line.StartsWith("\"main\"", StringComparison.Ordinal);
            }
            if (!main || !line.StartsWith("at ", StringComparison.Ordinal)) continue;
            int open = line.IndexOf('('), colon = line.LastIndexOf(':');
            if (open <= 3 || !line.EndsWith(")", StringComparison.Ordinal)) continue;
            var frame = new JsonObject { ["kind"] = "text", ["function"] = line.Substring(3, open - 3) };
            if (line.Substring(open) is not ("(Native Method)" or "(Native method)" or "(Unknown Source)"))
            {
                if (colon <= open + 1 ||
                    !int.TryParse(line.Substring(colon + 1, line.Length - colon - 2), NumberStyles.None,
                        CultureInfo.InvariantCulture, out int number)) continue;
                var file = line.Substring(open + 1, colon - open - 1);
                if (file != "unavailable")
                {
                    frame["file"] = file;
                    frame["line"] = number;
                }
            }
            frames.Add(frame);
        }
        return frames;
    }
}

public sealed partial class DuckpanelClient
{
    private readonly int? processId;
    private readonly Func<int, long, ExitRecord?>? exitRecord;
    private bool markFatal;

    private bool recoveryStarted;

    private void SaveCurrentRun()
    {
        if (!recoveryStarted || processId is not int pid || optedOut || !captureErrors) return;
        try
        {
            string path = storage.FilePath("run.json");
            File.WriteAllText(path + ".tmp", Json.Write(new JsonObject
            {
                ["pid"] = pid,
                ["release"] = string.IsNullOrEmpty(release) ? null : Cut(release!),
                ["app_version"] = automatic.GetValueOrDefault("$app_version"),
                ["environment"] = Cut(environment),
                ["session"] = session,
                ["groups"] = state.Groups,
                ["start"] = utcNow().ToUnixTimeMilliseconds()
            }));
            if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
            else File.Move(path + ".tmp", path);
        }
        catch (Exception)
        {
            DeleteNative("run.json");
            Warn("duckpanel: cannot save run");
        }
    }

    private (int Pid, long Start, JsonObject Identity)? ReadPreviousRun()
    {
        string? saved = ReadNative("run.json");
        try
        {
            if (saved != null && Json.Read(saved) is JsonObject run &&
                run.GetValueOrDefault("pid") is long id && id > 0 && id <= int.MaxValue &&
                run.GetValueOrDefault("start") is long start && start >= 0)
            {
                var identity = new JsonObject();
                foreach (var key in new[] { "release", "app_version", "environment" })
                    if (run.GetValueOrDefault(key) is string value) identity["$" + key] = value;
                if (run.GetValueOrDefault("session") is string sid) identity["$session_id"] = sid;
                if (run.GetValueOrDefault("groups") is JsonObject { Count: > 0 } groups) identity["$groups"] = groups;
                return ((int)id, start, identity);
            }
        }
        catch (Exception) { }
        return null;
    }

    private void MarkFatal()
    {
        markFatal = false;
        try { File.WriteAllText(storage.FilePath("crash-mark"), processId!.Value.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception) { Warn("duckpanel: cannot save crash mark"); }
    }

    private ExitRecord? ReadExit(int pid, long start)
    {
        try
        {
            var record = exitRecord?.Invoke(pid, start);
            return record?.Time >= start ? record : null;
        }
        catch (Exception) { return null; }
    }

    private bool ReportExit(ExitRecord? exit, JsonObject? identity)
    {
        if (exit == null) return false;
        string reason;
        string mechanism = "exit";
        switch (exit.Reason)
        {
            case 3 when exit.Importance <= 200: reason = "LOW_MEMORY"; mechanism = "oom"; break;
            case 4: reason = "CRASH"; break;
            case 5: reason = "CRASH_NATIVE"; break;
            case 6: reason = "ANR"; mechanism = "anr"; break;
            case 7: reason = "INITIALIZATION_FAILURE"; break;
            case 9: reason = "EXCESSIVE_RESOURCE_USAGE"; break;
            default: return false;
        }
        Report(exit.Reason == 3 ? "OutOfMemory" : reason, exit.Description ?? reason,
            exit.Reason == 6 ? exit.MainFrames() : new JsonArray(), false, null, true,
            mechanism: mechanism, eventTime: exit.Time, previous: identity, previousRun: true,
            probable: exit.Reason == 3 && exit.Probable);
        return true;
    }
}
