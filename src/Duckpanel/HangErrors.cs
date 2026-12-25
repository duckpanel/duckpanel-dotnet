using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;

namespace Duckpanel;

internal sealed class HangWatchdog : IDisposable
{
    private readonly DuckpanelClient client;
    private readonly Func<double> clock;
    private readonly Func<bool> debugging;
    private readonly Thread? thread;
    private volatile bool stopped, paused;
    internal bool Paused => paused;
    private double beat = double.NaN;
    private double sampled = double.NaN;

    internal HangWatchdog(DuckpanelClient client, Func<double> clock, Func<bool>? debugging = null)
    {
        this.client = client;
        this.clock = clock;
        this.debugging = debugging ?? (() => Debugger.IsAttached);
        if (debugging == null && client.CanSample)
        {
            thread = new Thread(Run) { IsBackground = true };
            thread.Start();
        }
    }

    internal void Beat() => Volatile.Write(ref beat, clock());
    internal void Pause()
    {
        paused = true;
        client.DiscardHang();
    }
    internal void Resume()
    {
        Volatile.Write(ref beat, double.NaN);
        paused = false;
    }

    private void Run()
    {
        while (!stopped)
        {
            Thread.Sleep(100);
            try { Poll(); }
            catch (Exception) { } // A platform sampler failure must not stop the app.
        }
    }

    internal void Poll()
    {
        double last = Volatile.Read(ref beat);
        if (paused || stopped || last == sampled || !(clock() - last >= client.HangErrorMs) ||
            !client.CanSample || client.HasOptedOut() || debugging()) return;
        sampled = last;
        if (client.SampleMain() is string record)
            client.SaveHang(record, () => !paused && !stopped && last == Volatile.Read(ref beat));
    }

    public void Dispose()
    {
        stopped = true;
        // A sample may be waiting for this worker to persist it.
        if (!client.OnWorker) thread?.Join();
    }
}

public sealed partial class DuckpanelClient
{
    private Func<string?>? nativeSampler;
    private (NativeStack Stack, JsonObject Context, long Time)? hang;
    internal bool OnWorker => Thread.CurrentThread == owner;
    internal double HangErrorMs { get; }
    internal bool CanSample => captureErrors && performance.Hangs && HangErrorMs > 0 && nativeSampler != null;
    internal string? SampleMain() => nativeSampler?.Invoke();
    internal HangWatchdog StartHangWatchdog() => new(this, MonotonicNow);

    private double ValidateHangError(double ms)
    {
        if (!double.IsFinite(ms))
        {
            Warn("duckpanel: hang_error_ms must be finite, using 2000");
            ms = 2000;
        }
        if (ms <= 0 || ms >= HangThreshold) return ms;
        if (nativeSampler != null)
            Warn("duckpanel: hang_error_ms clamped to " + HangThreshold.ToString(CultureInfo.InvariantCulture));
        return HangThreshold;
    }

    internal void SaveHang(string record, Func<bool>? current = null) => Persist(() =>
    {
        if (!CanSample || optedOut || current?.Invoke() == false ||
            NativeStack.Parse(record, inode, appRoot, processId) is not { Signal: null, Void: false } stack || stack.Frames.Count == 0) return;
        var context = NativeContext();
        long time = utcNow().ToUnixTimeMilliseconds();
        hang = (stack, context, time);
        var path = storage.FilePath("hang.json");
        File.WriteAllText(path + ".tmp", Json.Write(new { version = 1, record, context, time, ms = HangErrorMs }));
        if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
        else File.Move(path + ".tmp", path);
    });

    private void RecoverHang(string saved, int? previousPid)
    {
        if (Json.Read(saved) is not JsonObject data || data.GetValueOrDefault("version") is not 1L ||
            data.GetValueOrDefault("time") is not long time || time < 0 ||
            data.GetValueOrDefault("context") is not JsonObject context ||
            data.GetValueOrDefault("record") is not string record ||
            NativeStack.Parse(record, inode, appRoot, previousPid) is not { Signal: null, Void: false } stack || stack.Frames.Count == 0 ||
            data.GetValueOrDefault("ms") is not (long or double)) return;
        double ms = Convert.ToDouble(data["ms"], CultureInfo.InvariantCulture);
        if (double.IsFinite(ms) && ms > 0) ReportHang(stack, context, time, ms, true);
    }

    internal void DiscardHang() => Persist(() =>
    {
        if (hang == null) return;
        hang = null;
        DeleteNative("hang.json");
    }, eventOnly: true);

    private void FinishHang(double ms)
    {
        if (hang is not { } saved) return;
        hang = null;
        if (!double.IsFinite(ms) || ms < HangErrorMs || optedOut)
        {
            DeleteNative("hang.json");
            return;
        }
        dirty = true;
        clearHang = true;
        capturing = true;
        try { ReportHang(saved.Stack, saved.Context, saved.Time, ms, false); }
        catch (Exception) { Warn("duckpanel: cannot capture error"); }
        finally { capturing = false; }
    }

    private void ReportHang(NativeStack stack, JsonObject context, long time, double ms, bool fatal)
    {
        var duration = ms.ToString(CultureInfo.InvariantCulture);
        Report("Hang", $"Main thread blocked for at least {duration} ms", stack.Frames, false, null, fatal,
            stack.Modules, "hang", time, context, previousRun: fatal);
    }
}
