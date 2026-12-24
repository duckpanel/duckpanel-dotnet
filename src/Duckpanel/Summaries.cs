using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Duckpanel;

public sealed partial class DuckpanelClient
{
    private static readonly int[] FrameBounds = { 4, 8, 12, 17, 25, 33, 50, 75, 100, 150, 250, 400, 700, 1000, 2000 };
    private static readonly int[] CallBounds = { 10, 25, 50, 100, 150, 250, 400, 600, 1000, 1500, 2500, 4000, 6000, 10000, 30000 };

    private sealed class Histogram
    {
        internal readonly int[] Buckets = new int[16];
        internal int Failed;
    }

    private readonly Dictionary<string, Histogram> frames = new();
    private readonly Dictionary<(string Endpoint, string Method), Histogram> calls = new();
    private double? windowEnd;

    internal static int Bucket(bool frame, double ms)
    {
        var bounds = frame ? FrameBounds : CallBounds;
        int i = 0;
        while (i < bounds.Length && ms > bounds[i]) i++;
        return i;
    }

    private readonly Action drainFrames;
    private volatile bool windowOpen;
    private (double[] Times, double[] Values) pending = (new double[1024], new double[1024]);
    private (double[] Times, double[] Values) draining = (new double[1024], new double[1024]);
    private int pendingCount;
    private long acceptedFrames;
    private readonly Queue<long> screenBoundaries = new();

    internal void RecordFrame(double ms)
    {
        if (closed || ReadTimerClock() is not double at) return;
        lock (commands)
        {
            if (closed || optedOut || pendingCount == pending.Values.Length) return;
            pending.Times[pendingCount] = at;
            pending.Values[pendingCount++] = ms;
            acceptedFrames++;
            if (pendingCount == 120 || (pendingCount == 1 && !windowOpen)) Post(drainFrames);
        }
    }

    private void DrainFrames() => DrainFrames(false);

    private void DrainFrames(bool changingScreen)
    {
        int count;
        lock (commands)
        {
            // A queued screen change may already have frames on both sides of it.
            long end = screenBoundaries.Count == 0 ? acceptedFrames : screenBoundaries.Peek();
            if (changingScreen) screenBoundaries.Dequeue();
            count = (int)Math.Max(0, end - (acceptedFrames - pendingCount));
            if (count == 0) return;
            (pending, draining) = (draining, pending);
            pendingCount -= count;
            if (pendingCount > 0)
            {
                Array.Copy(draining.Times, count, pending.Times, 0, pendingCount);
                Array.Copy(draining.Values, count, pending.Values, 0, pendingCount);
            }
        }
        for (int i = 0; i < count; i++)
            Measure(PerformanceKind.Frames, draining.Values[i], at: draining.Times[i]);
    }

    internal void RecordCall(string endpoint, string method, double ms, int? status) =>
        Post(() => Measure(PerformanceKind.Network, ms, endpoint, method, status));

    private void Measure(PerformanceKind kind, double ms, string endpoint = "", string method = "", int? status = null, double? at = null)
    {
        if (!Measures(kind)) return;
        try
        {
            ms = Math.Round(ms, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(ms) || ms < 0)
            {
                Warn("duckpanel: invalid performance duration");
                return;
            }
            double now = at ?? monotonicClock();
            if (now >= windowEnd) EndWindow();
            windowEnd ??= now + 60000;
            windowOpen = true;
            bool frame = kind == PerformanceKind.Frames;
            var histogram = frame
                ? Group(frames, screenName ?? "unknown", 10, "other")
                : Group(calls, (endpoint, method.ToUpperInvariant()), 50, ("other", "OTHER"));
            histogram.Buckets[Bucket(frame, ms)]++;
            if (!frame && (status == null || status >= 500)) histogram.Failed++;
        }
        catch (Exception) { Warn("duckpanel: cannot process input"); }
    }

    private static Histogram Group<T>(Dictionary<T, Histogram> groups, T key, int limit, T overflow) where T : notnull
    {
        if (groups.TryGetValue(key, out var histogram)) return histogram;
        if (groups.Count >= limit)
        {
            if (groups.TryGetValue(overflow, out histogram)) return histogram;
            key = overflow;
        }
        return groups[key] = new Histogram();
    }

    internal Task CheckDueAsync()
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Post(() => { CheckWindow(); done.SetResult(true); }) ? done.Task : worker;
    }

    internal static long SummaryDeadline(long elapsed, double remaining) => elapsed + (long)Math.Ceiling(remaining);

    private long CheckWindow()
    {
        DrainFrames();
        if (windowEnd.HasValue && ReadTimerClock() is double now)
        {
            double remaining = windowEnd.Value - now;
            if (remaining > 0) return SummaryDeadline(clock.ElapsedMilliseconds, remaining);
            EndWindow();
        }
        return long.MaxValue;
    }

    private void ClearWindow()
    {
        windowOpen = false;
        windowEnd = null;
        frames.Clear();
        calls.Clear();
    }

    private void EndWindow()
    {
        if (!windowEnd.HasValue) return;
        try
        {
            foreach (var pair in frames)
                RecordPerformance("$frame_stats", new Dictionary<string, object?>
                {
                    ["$scene"] = pair.Key,
                    ["$buckets"] = pair.Value.Buckets
                });
            foreach (var pair in calls)
                RecordPerformance("$network_stats", new Dictionary<string, object?>
                {
                    ["$endpoint"] = pair.Key.Endpoint,
                    ["$method"] = pair.Key.Method,
                    ["$buckets"] = pair.Value.Buckets,
                    ["$failed"] = pair.Value.Failed
                });
        }
        catch (Exception) { Warn("duckpanel: cannot process input"); }
        finally { ClearWindow(); }
    }
}
