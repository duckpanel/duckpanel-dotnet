using System;
using System.Collections.Generic;

namespace Duckpanel;

internal sealed class Ttl
{
    private const int Limit = 3650;
    private const string Warning = "duckpanel: ttl must be { months, weeks, days } in whole numbers, adding up to 1 to 3650 days; ignored";
    private readonly int months;
    private readonly int extraDays;

    private Ttl(int months, int extraDays)
    {
        this.months = months;
        this.extraDays = extraDays;
    }

    internal static Ttl? Parse(object input)
    {
        if (Wire.Snapshot(input)?.Data is not Dictionary<string, object?> map) return null;
        int months = 0, weeks = 0, days = 0;
        foreach (var part in map)
        {
            if (part.Value is not (long or double)) return null;
            double n = Convert.ToDouble(part.Value);
            if (n < 0 || n > Limit || n != Math.Truncate(n)) return null;
            switch (part.Key)
            {
                case "months": months = (int)n; break;
                case "weeks": weeks = (int)n; break;
                case "days": days = (int)n; break;
                default: return null;
            }
        }
        return months + weeks + days == 0 ? null : new Ttl(months, weeks * 7 + days);
    }

    internal static Ttl? Validate(object? input, DateTimeOffset now, Action<string> warn)
    {
        if (input == null) return null;
        if (Parse(input) is Ttl ttl
            && ttl.DaysAt(now) is >= 1 and <= Limit) return ttl;
        warn(Warning);
        return null;
    }

    internal int DaysAt(DateTimeOffset time)
    {
        var start = time.UtcDateTime.Date;
        return (start.AddMonths(months) - start).Days + extraDays;
    }

    internal int EventDays(DateTimeOffset time) => Math.Min(Limit, DaysAt(time));
}
