using System;
using System.Collections.Generic;

namespace Duckpanel;

/// <summary>Turns each kind of performance measuring on or off. Every kind is on by default.</summary>
public sealed class PerformanceOptions
{
    public bool AppStart { get; set; } = true;
    public bool ScreenLoad { get; set; } = true;
    public bool Hangs { get; set; } = true;
    public bool Frames { get; set; } = true;
    public bool Network { get; set; } = true;

    internal PerformanceOptions Copy() => (PerformanceOptions)MemberwiseClone();
}

internal enum PerformanceKind { AppStart, ScreenLoad, Hangs, Frames, Network }

public sealed partial class DuckpanelClient
{
    private readonly PerformanceOptions performance;
    private readonly double sampleRate;
    private bool sampled;

    private double ValidateRate(double rate)
    {
        if (!double.IsFinite(rate))
        {
            Warn("duckpanel: performance_sample_rate must be finite, using 1");
            return 1;
        }
        if (rate < 0 || rate > 1) Warn("duckpanel: performance_sample_rate clamped to 0..1");
        return Math.Clamp(rate, 0, 1);
    }

    internal bool Measures(PerformanceKind kind) => ready.Task.IsCompleted && !optedOut && kind switch
    {
        PerformanceKind.AppStart => performance.AppStart,
        PerformanceKind.ScreenLoad => sampled && performance.ScreenLoad,
        PerformanceKind.Hangs => performance.Hangs,
        PerformanceKind.Frames => sampled && performance.Frames,
        PerformanceKind.Network => sampled && performance.Network,
        _ => false
    };

    private readonly Func<double> monotonicClock;
    private readonly Dictionary<string, double> timers = new();

    private double? ReadTimerClock()
    {
        try { return monotonicClock(); }
        catch (Exception) { return null; }
    }

    /// <summary>Starts or restarts a named timer. Up to 100 names can run at once.</summary>
    public void Time(string name)
    {
        var start = ReadTimerClock();
        Post(() =>
        {
            if (optedOut) return;
            if (!start.HasValue) Warn("duckpanel: cannot read timer clock");
            else if (!Validation.ValidName(name)) Warn("duckpanel: timer name must contain 1 to 255 characters");
            else if (timers.Count >= 100 && !timers.ContainsKey(name)) Warn("duckpanel: 100 timers already running");
            else
            {
                if (timers.ContainsKey(name)) Warn("duckpanel: timer already running, restarting");
                timers[name] = start.Value;
            }
        });
    }

    /// <summary>Stops a timer and records elapsed milliseconds. Property keys must not start with $.</summary>
    public void TimeEnd(string name, object? properties = null)
    {
        var end = ReadTimerClock();
        Persist(() =>
        {
            if (optedOut) return;
            if (!Validation.ValidName(name) || !timers.Remove(name, out double start))
            {
                Warn("duckpanel: timer is not running");
                return;
            }
            if (!end.HasValue)
            {
                Warn("duckpanel: cannot read timer clock");
                return;
            }
            double duration = Math.Round(end.Value - start, MidpointRounding.AwayFromZero);
            if (!(duration >= 0 && duration <= 86_400_000))
            {
                Warn("duckpanel: timing outside 0 to 24 hours");
                return;
            }
            RecordPerformance("$timing", new Dictionary<string, object?>
            {
                ["$name"] = name,
                ["$duration_ms"] = (int)duration
            }, properties);
        }, eventOnly: true);
    }

    private void RecordPerformance(string name, Dictionary<string, object?> fields, object? properties = null)
    {
        if (optedOut) return;
        var merged = new Dictionary<string, object?>();
        foreach (var pair in automatic)
            if (pair.Key is "$platform" or "$os" or "$os_version" or "$app_version" or "$device_model")
                merged[pair.Key] = pair.Value;

        var now = utcNow();
        bool summary = name is "$frame_stats" or "$network_stats";
        var nextSession = session;
        if (!summary)
        {
            if (now - lastEvent > TimeSpan.FromMinutes(30)) nextSession = Guid.NewGuid().ToString();
            merged["$session_id"] = nextSession;
        }
        if (properties != null)
        {
            if (Properties(properties) is not JsonValue caller) return;
            foreach (var pair in (Dictionary<string, object?>)caller.Data!)
            {
                if (pair.Key.StartsWith("$", StringComparison.Ordinal))
                {
                    Warn("duckpanel: timing property keys cannot start with $");
                    return;
                }
                merged[pair.Key] = pair.Value;
            }
        }
        foreach (var pair in fields) merged[pair.Key] = pair.Value;
        if (Validation.Track(name, merged, Warn, performance: true) is not JsonValue snapshot) return;
        if (!summary)
        {
            session = nextSession;
            lastEvent = now;
        }
        Enqueue(Wire.Event(name, now.ToUnixTimeMilliseconds(), state.DistinctId, snapshot, lifetime?.EventDays(now)));
    }
}
