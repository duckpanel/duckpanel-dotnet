using System;
using System.Collections.Generic;
using System.Text;

namespace Duckpanel;

internal static class Validation
{
    internal static JsonValue? Track(string name, object props, Action<string> warn, bool performance = false, bool group = false)
    {
        JsonValue? Reject(string reason)
        {
            warn("duckpanel: " + reason);
            return null;
        }

        if (!ValidName(name)) return Reject("event name must contain 1 to 255 characters");
        if (name == "$error") return Reject("$error is reserved for error capture");
        if (!group && name == "$group_set") return Reject("$group_set is reserved for group updates");
        if (!performance && name is "$timing" or "$app_start" or "$screen_load" or "$web_vitals" or "$hang" or "$frame_stats" or "$network_stats")
            return Reject($"{name} is the SDK's own event name, ignored");
        if (Wire.Snapshot(props) is not JsonValue snapshot || snapshot.Data is not Dictionary<string, object?> map)
            return Reject("properties cannot be encoded as a JSON object");

        int count = 0;
        foreach (var property in map)
        {
            if (++count > 255) return Reject("more than 255 properties");
            if (Encoding.UTF8.GetByteCount(Json.Write(property.Value)) > 8192)
                return Reject("property value exceeds 8192 bytes");
            if (TooDeep(property.Value, 3)) return Reject("property value exceeds depth 3");
        }
        return snapshot;
    }

    internal static bool ValidName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        int count = 0;
        for (int i = 0; i < name.Length; i++)
        {
            if (++count > 255) return false;
            if (char.IsSurrogatePair(name, i)) i++;
            else if (char.IsSurrogate(name[i])) return false;
        }
        return true;
    }

    private static bool TooDeep(object? value, int remaining)
    {
        if (value is List<object?> list)
        {
            if (remaining == 0) return true;
            foreach (var child in list)
                if (TooDeep(child, remaining - 1)) return true;
        }
        if (value is Dictionary<string, object?> map)
        {
            if (remaining == 0) return true;
            foreach (var child in map)
                if (TooDeep(child.Value, remaining - 1)) return true;
        }
        return false;
    }
}
