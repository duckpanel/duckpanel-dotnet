using System.Text;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private string RunFile => Path.Combine(directory.FullName, "run.json");
    private string Mark => Path.Combine(directory.FullName, "crash-mark");

    private async Task LaunchExit(int? pid)
    {
        options.ProcessId = pid;
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("stone")]
    [InlineData("handler")]
    [InlineData("legacy")]
    [InlineData("null")]
    [InlineData("unset")]
    public async Task PreviousRunIdentity(string source)
    {
        options.Release = source == "unset" ? null : "old";
        options.AppVersion = source == "unset" ? "" : "1";
        options.Environment = "staging";
        options.ProcessId = 42;
        await using (var first = Open())
        {
            first.RecoverNative();
            first.Group("team", "old");
        }
        if (source == "legacy") File.WriteAllText(RunFile, "{\"pid\":42,\"start\":1}");
        if (source == "null")
            File.WriteAllText(RunFile, """{"pid":42,"start":1,"release":null,"app_version":null,"session":null}""");
        var run = Parse(File.ReadAllText(RunFile));
        if (source == "handler") File.WriteAllText(Previous, Crash + Stack);
        options.Release = "new";
        options.AppVersion = "2";
        options.Environment = "production";
        options.ExitRecord = (_, start) => new ExitRecord
        {
            Reason = source is "stone" or "handler" ? 5 : 4,
            Time = start,
            Trace = source == "stone" ? Stone(Backtrace("/lib")) : null
        };
        options.ProcessId = 43;
        await using var client = Open();
        client.Group("team", "new");
        client.Screen("startup");
        client.RecoverNative();
        await client.FlushAsync();
        var p = Props(Assert.Single(Events()));
        if (source is "legacy" or "null") Assert.False(p.TryGetProperty("$groups", out _));
        else Assert.Equal("old", p.GetProperty("$groups").GetProperty("team").GetString());
        Assert.False(p.TryGetProperty("$session_start", out _));
        Assert.Equal(source is "stone" or "handler" ? "signal" : "exit", p.GetProperty("$mechanism").GetString());
        if (source is "unset" or "legacy" or "null")
        {
            Assert.False(p.TryGetProperty("$release", out _));
            Assert.False(p.TryGetProperty("$app_version", out _));
        }
        else
        {
            Assert.Equal("old", p.GetProperty("$release").GetString());
            Assert.Equal("1", p.GetProperty("$app_version").GetString());
        }
        if (source is not ("legacy" or "null"))
        {
            Assert.Equal(run.GetProperty("session").GetString(), p.GetProperty("$session_id").GetString());
            Assert.Equal("staging", p.GetProperty("$environment").GetString());
        }
        else
        {
            Assert.False(p.TryGetProperty("$session_id", out _));
            Assert.False(p.TryGetProperty("$environment", out _));
        }
        Assert.False(p.TryGetProperty("$screen_name", out _));
        Assert.Empty(p.GetProperty("$trail").EnumerateArray());
    }

    [Theory]
    [InlineData("fatal", null)]
    [InlineData("android", null)]
    [InlineData("ndk", null)]
    [InlineData("ndk", "$environment")]
    [InlineData("mac", null)]
    [InlineData("mac", "$release")]
    [InlineData("mac", "$environment")]
    [InlineData("mac", "$app_version")]
    [InlineData("mac", "$session_id")]
    [InlineData("mac", "$screen_name")]
    [InlineData("mac", "$trail")]
    [InlineData("hang", null)]
    [InlineData("hang", "$session_id")]
    [InlineData("hang", "$environment")]
    public async Task RecoveredContext(string source, string? missing)
    {
        byte[] bytes = [];
        options.CrashContext = value => bytes = value;
        options.NativeSampler = () => Header + Stack;
        options.ProcessId = source is "android" or "ndk" ? 42 : null;
        options.Release = "old";
        options.AppVersion = "1";
        options.Environment = "staging";
        await using (var first = Open())
        {
            first.RecoverNative();
            first.Screen("old screen");
            if (source == "hang") SaveHang(first);
            if (source == "fatal") first.CaptureUnhandled(new Exception(), true);
        }

        var saved = System.Text.Json.Nodes.JsonNode.Parse(bytes)!.AsObject();
        if (missing != null) saved.Remove(missing);
        if (source == "hang" && missing != null)
        {
            var hang = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Saved))!;
            hang["context"]!.AsObject().Remove(missing);
            File.WriteAllText(Saved, hang.ToJsonString());
        }
        if (source is "mac" or "android")
        {
            var json = saved.ToJsonString();
            File.WriteAllText(Previous, Crash.Replace("2\n{}", Encoding.UTF8.GetByteCount(json) + "\n" + json) + Stack);
        }
        if (source == "ndk")
        {
            // Android record form; run.json from this old SDK run has no environment either.
            var json = saved.ToJsonString();
            File.WriteAllText(Previous, AndroidHeader.Replace("21\n{\"$screen_name\":\"é\"}",
                Encoding.UTF8.GetByteCount(json) + "\n" + json) + AndroidFrames + AndroidMaps);
            if (missing != null)
            {
                var run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(RunFile))!.AsObject();
                run.Remove("environment");
                File.WriteAllText(RunFile, run.ToJsonString());
            }
        }
        options.ProcessId = source is "android" or "ndk" ? 43 : null;
        options.Release = "new";
        options.AppVersion = "2";
        options.Environment = "production";
        await using var next = Open();
        next.Screen("startup");
        next.RecoverNative();
        await next.FlushAsync();
        var p = Props(Assert.Single(Events()));
        foreach (var field in new[] { "$release", "$app_version", "$session_id", "$screen_name", "$environment" })
            if (field == missing) Assert.False(p.TryGetProperty(field, out _));
            else Assert.Equal(field switch { "$app_version" => "1", "$environment" => "staging", _ => saved[field]!.GetValue<string>() },
                p.GetProperty(field).GetString());
        var trail = p.GetProperty("$trail").EnumerateArray();
        if (missing == "$trail") Assert.Empty(trail);
        else Assert.Equal("old screen", Assert.Single(trail).GetProperty("message").GetString());
    }

    [Fact]
    public async Task SavedContextWins()
    {
        options.Release = "run";
        await LaunchExit(42);
        const string context = "{\"$release\":\"saved\",\"$session_id\":\"original\"}";
        File.WriteAllText(Previous, Crash.Replace("context 2\n{}", $"context {context.Length}\n{context}") + Stack);
        await LaunchExit(43);
        var p = Props(Assert.Single(Events()));
        Assert.Equal("saved", p.GetProperty("$release").GetString());
        Assert.Equal("original", p.GetProperty("$session_id").GetString());
    }

    [Theory]
    [InlineData("initial")]
    [InlineData("reset")]
    [InlineData("toggle")]
    public async Task ResumeRun(string flow)
    {
        options.ProcessId = 42;
        options.OptOutByDefault = flow == "initial";
        byte[] context = [];
        options.CrashContext = bytes => context = bytes;
        string? expected;
        await using (var client = Open())
        {
            client.RecoverNative();
            if (flow == "reset") client.Reset();
            else
            {
                if (flow == "toggle") client.OptOut();
                Assert.False(File.Exists(RunFile));
                client.OptIn();
            }
            client.Screen("active");
            await client.FlushAsync();
            expected = Parse(Encoding.UTF8.GetString(context)).GetProperty("$session_id").GetString();
        }
        File.WriteAllText(Previous, AndroidHeader + AndroidFrames + AndroidMaps);
        await LaunchExit(43);
        var p = Props(Assert.Single(Events()));
        Assert.Equal("signal", p.GetProperty("$mechanism").GetString());
        Assert.Equal(expected, p.GetProperty("$session_id").GetString());
    }

    [Theory]
    [InlineData(3, 200, "OutOfMemory", "oom")]
    [InlineData(3, 100, "OutOfMemory", "oom", true)]
    [InlineData(3, 201, null, null)]
    [InlineData(4, 0, "CRASH", "exit")]
    [InlineData(5, 0, "CRASH_NATIVE", "exit")]
    [InlineData(6, 0, "ANR", "anr")]
    [InlineData(7, 0, "INITIALIZATION_FAILURE", "exit")]
    [InlineData(9, 0, "EXCESSIVE_RESOURCE_USAGE", "exit")]
    [InlineData(10, 0, null, null)]
    public async Task ExitRecordTable(int reason, int importance, string? type, string? mechanism, bool probable = false)
    {
        File.WriteAllText(RunFile, "broken");
        var calls = new List<(int, long)>();
        int seen = 0;
        options.BeforeSend = p => { seen++; return p; };
        options.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1000);
        options.ExitRecord = (pid, start) =>
        {
            calls.Add((pid, start));
            return pid == 12 ? new ExitRecord
            {
                Reason = reason,
                Time = 1100,
                Importance = importance,
                Probable = probable,
                Description = probable ? "deduced" : null
            } : null;
        };
        await LaunchExit(12);
        options.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1200);
        await LaunchExit(13);
        await LaunchExit(14);
        Assert.Equal(new[] { (12, 1000L), (13, 1200L) }, calls);
        Assert.Equal(14, Parse(File.ReadAllText(RunFile)).GetProperty("pid").GetInt32());
        Assert.Equal(type == null ? 0 : 1, seen);
        if (type == null) { Assert.Empty(Events()); return; }
        var item = Assert.Single(Events());
        Assert.Equal(1100, item.GetProperty("time").GetInt64());
        var p = Props(item);
        Assert.Equal(type, p.GetProperty("$error_type").GetString());
        Assert.Equal(mechanism, p.GetProperty("$mechanism").GetString());
        Assert.Equal(probable ? "deduced" : reason == 3 ? "LOW_MEMORY" : type, p.GetProperty("$error_message").GetString());
        Assert.True(p.GetProperty("$fatal").GetBoolean());
        Assert.False(p.GetProperty("$handled").GetBoolean());
        Assert.False(p.TryGetProperty("$attachments", out _));
        Assert.Equal(probable, p.TryGetProperty("$probable", out var flag));
        if (probable) Assert.True(flag.GetBoolean());
    }

    [Fact]
    public async Task ExitRecordBeforeStartIsIgnored()
    {
        await LaunchExit(1);
        options.ExitRecord = (_, start) => new ExitRecord { Reason = 4, Time = start - 1 };
        await LaunchExit(2);
        Assert.Empty(Events());
    }

    [Fact]
    public async Task ExitRecordFailedSaveConsumesPreviousRun()
    {
        await LaunchExit(1);
        var calls = new List<int>();
        options.ExitRecord = (pid, _) => { calls.Add(pid); return null; };
        Directory.CreateDirectory(RunFile + ".tmp");
        await LaunchExit(2);
        Directory.Delete(RunFile + ".tmp");
        await LaunchExit(3);
        Assert.Equal(new[] { 1 }, calls);
    }

    [Theory]
    [InlineData("Native Method")]
    [InlineData("Native method")]
    [InlineData("Unknown Source")]
    [InlineData("unavailable:42")]
    public async Task ExitRecordWithoutLocation(string source)
    {
        await LaunchExit(1);
        var trace = Encoding.UTF8.GetBytes($"\"main\"\n  at a.B.c({source})\n");
        options.ExitRecord = (_, start) => new ExitRecord { Reason = 6, Time = start, Trace = trace };
        await LaunchExit(2);
        var frame = Assert.Single(Props(Assert.Single(Events())).GetProperty("$frames").EnumerateArray());
        Assert.Equal("text", frame.GetProperty("kind").GetString());
        Assert.Equal("a.B.c", frame.GetProperty("function").GetString());
        Assert.False(frame.TryGetProperty("file", out _));
        Assert.False(frame.TryGetProperty("line", out _));
    }

    [Fact]
    public void ExitRecordSelection()
    {
        Assert.True(ExitRecord.Matches(3, 100, "app", 3, 100, "app"));
        Assert.False(ExitRecord.Matches(3, 100, "app", 4, 100, "app"));
        Assert.False(ExitRecord.Matches(3, 100, "app", 3, 99, "app"));
        Assert.False(ExitRecord.Matches(3, 100, "app", 3, 100, "app:other"));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(101, 100)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(-2, 1)]
    [InlineData(-3, 1)]
    public async Task ExitRecordTrace(int count, int expected)
    {
        await LaunchExit(1);
        const string line = "  at pkg.Class.method(File.java:12)\n";
        var trace = Encoding.UTF8.GetBytes("\"worker\"\n" + line + "\"main\" prio=5\n" +
            string.Concat(Enumerable.Repeat(line, count < 0 ? 1 : count)) + "\"other\"\n" + line);
        if (count == -1) trace = [255];
        if (count == -2)
        {
            Array.Resize(ref trace, 512 * 1024 + 1);
            trace[^2] = 0xc3;
            trace[^1] = 0xa9;
        }
        if (count == -3) Array.Resize(ref trace, 512 * 1024);
        options.ExitRecord = (_, start) => new ExitRecord { Reason = 6, Time = start, Trace = trace };
        await LaunchExit(2);
        var frames = Props(Assert.Single(Events())).GetProperty("$frames");
        Assert.Equal(expected, frames.GetArrayLength());
        if (expected == 0) return;
        Assert.Equal("text", frames[0].GetProperty("kind").GetString());
        Assert.Equal("pkg.Class.method", frames[0].GetProperty("function").GetString());
        Assert.Equal("File.java", frames[0].GetProperty("file").GetString());
        Assert.Equal(12, frames[0].GetProperty("line").GetInt32());
    }

    [Theory]
    [InlineData("native", "signal")]
    [InlineData("fatal", "exception")]
    [InlineData("fatal-trace", "exception")]
    [InlineData("hang", "exit")]
    [InlineData("bad-mark", "exit")]
    public async Task ExitRecordPrecedence(string source, string mechanism)
    {
        options.ProcessId = 7;
        options.NativeSampler = () => Header + Stack;
        await using (var client = Open())
        {
            client.RecoverNative();
            if (source == "hang")
            {
                SaveHang(client);
                Assert.True(File.Exists(Saved));
            }
            if (source is "fatal" or "fatal-trace")
            {
                client.CaptureUnhandled(new Exception(), true);
                Assert.Equal("7", File.ReadAllText(Mark));
            }
        }
        if (source == "native") File.WriteAllText(Previous, Crash + Stack);
        if (source == "bad-mark") File.WriteAllText(Mark, "bad");
        var trace = source == "fatal-trace" ? Stone(Backtrace("/lib"), pid: 7) : null;
        options.ExitRecord = (_, start) => new ExitRecord { Reason = 5, Time = start, Trace = trace };
        await LaunchExit(8);
        Assert.Equal(mechanism, Props(Assert.Single(Events())).GetProperty("$mechanism").GetString());
        Assert.False(File.Exists(Mark) || File.Exists(Saved) || File.Exists(Previous));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitRecordDisabled(bool consent)
    {
        await LaunchExit(1);
        foreach (var path in new[] { Mark, Previous, Saved }) File.WriteAllText(path, "1");
        options.CaptureErrors = !consent;
        options.OptOutByDefault = !consent;
        int calls = 0;
        options.ExitRecord = (_, _) => { calls++; return null; };
        await LaunchExit(2);
        Assert.Equal(0, calls);
        Assert.False(File.Exists(Mark) || File.Exists(Saved) || File.Exists(Previous));
    }

    [Fact]
    public async Task ExitRecordWithoutPid()
    {
        await LaunchExit(1);
        var run = File.ReadAllText(RunFile);
        int calls = 0;
        options.ExitRecord = (_, _) => { calls++; return null; };
        File.WriteAllText(Previous, Crash + Stack);
        await LaunchExit(null);
        Assert.Equal(0, calls);
        Assert.Equal(run, File.ReadAllText(RunFile));
        Assert.Equal("signal", Props(Assert.Single(Events())).GetProperty("$mechanism").GetString());
    }
}
