using System.Collections.Generic;
using System.Linq;

namespace Duckpanel;

internal sealed class ErrorLimiter
{
    private sealed class Window
    {
        internal readonly Queue<long> Times = new();
        internal long Seen;
        internal int Suppressed;
    }

    private readonly Dictionary<string, Window> windows = new();
    private long sequence;
    internal int Count => windows.Count;

    // Null means suppressed. Otherwise return the repeats for this report.
    internal int? Admit(string key, long now)
    {
        if (!windows.TryGetValue(key, out var window))
        {
            if (Count == 1000)
            {
                foreach (var pair in windows.ToArray())
                    if (now - pair.Value.Times.Last() >= 60000) windows.Remove(pair.Key);
                if (Count == 1000) windows.Remove(windows.OrderBy(p => p.Value.Seen).First().Key);
            }
            windows[key] = window = new Window();
        }
        window.Seen = ++sequence;
        while (window.Times.Count > 0 && now - window.Times.Peek() >= 60000) window.Times.Dequeue();
        if (window.Times.Count >= 5)
        {
            window.Suppressed++;
            return null;
        }
        window.Times.Enqueue(now);
        int repeats = window.Suppressed;
        window.Suppressed = 0;
        return repeats;
    }
}
