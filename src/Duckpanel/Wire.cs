using System;
using System.Collections.Generic;

namespace Duckpanel;

internal static class Wire
{
    internal static string Path(string key) => "/v1/batch?key=" + Uri.EscapeDataString(key);

    internal static JsonValue Event(string name, long time, string distinctId, object props, int? ttlDays = null)
    {
        var snapshot = props is JsonValue value ? value : Snapshot(props);
        if (string.IsNullOrEmpty(distinctId) || snapshot?.Data is not Dictionary<string, object?> fields || ttlDays is < 1 or > 3650)
            throw new ArgumentException("Invalid event fields");
        var item = new Dictionary<string, object?>
        {
            ["event"] = name,
            ["time"] = time,
            ["distinct_id"] = distinctId,
            ["props"] = fields
        };
        if (ttlDays.HasValue) item["ttl_days"] = ttlDays.Value;
        return new JsonValue(item);
    }

    internal static string Batch(Guid batchId, IReadOnlyList<JsonValue> events, int dropped = 0)
    {
        if (events.Count is < 1 or > 500 || dropped < 0)
            throw new ArgumentException("Invalid batch counts");
        var sdk = new Dictionary<string, object?> { ["name"] = Sdk.Name, ["version"] = Sdk.Version };
        if (dropped != 0) sdk["dropped"] = dropped;
        return Json.Write(new { batch_id = batchId, sdk, events });
    }

    internal static JsonValue? Snapshot(object input)
    {
        try { return new JsonValue(Json.Read(Json.Write(input))); }
        catch (Exception) { return null; }
    }
}
