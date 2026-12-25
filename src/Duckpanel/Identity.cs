using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Duckpanel;

public sealed partial class DuckpanelClient
{
    private readonly Func<DateTimeOffset> utcNow;
    private readonly Dictionary<string, object> automatic;
    private readonly string? release;
    private readonly string environment;
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool optedOut;
    private string session = Guid.NewGuid().ToString();
    private string? markedSession;
    private DateTimeOffset? lastEvent;
    private readonly Queue<(long Time, string Name, JsonValue? Data)> trail = new();
    internal int TrailCount => trail.Count;

    internal static Dictionary<string, object> AutomaticProperties(DuckpanelOptions options)
    {
        var platform = options.Platform ?? (
            RuntimeInformation.IsOSPlatform(OSPlatform.Create("ANDROID")) ? "android" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Create("IOS")) ? "ios" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" :
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : "dotnet");
        var props = new Dictionary<string, object>
        {
            ["$platform"] = platform,
            ["$os"] = platform
        };
        var osVersion = options.OsVersion ?? Environment.OSVersion.Version.ToString();
        if (osVersion.Length > 0) props["$os_version"] = osVersion;
        if (!string.IsNullOrEmpty(options.DeviceModel)) props["$device_model"] = options.DeviceModel!;
        if (!string.IsNullOrEmpty(options.Screen)) props["$screen"] = options.Screen!;
        var locale = CultureInfo.CurrentCulture.IetfLanguageTag;
        if (locale.Length > 0) props["$locale"] = locale.Replace('_', '-');
        var version = options.AppVersion ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString();
        if (!string.IsNullOrEmpty(version)) props["$app_version"] = version!;
        return props;
    }

    private void AwaitLoad()
    {
        if (Thread.CurrentThread != owner) ready.Task.GetAwaiter().GetResult();
    }

    public string DistinctId
    {
        get { AwaitLoad(); return state?.DistinctId ?? ""; }
    }

    public bool HasOptedOut()
    {
        AwaitLoad();
        return optedOut;
    }

    private void ClearPending()
    {
        waiting.Clear();
        ClearAttachments();
        lock (logRing) logRing.Clear();
        state.Pending.Clear();
        state.Outbox.Clear();
        state.Dropped = 0;
        deadline = long.MaxValue;
    }

    private readonly string ownEndpoint;
    private readonly Func<string, string, string, string?>? networkName;

    internal static string? EndpointName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;
        return uri.Authority.ToLowerInvariant() + RouteName(uri.AbsolutePath);
    }

    internal void MeasureCall(string url, string method, double ms, int? status)
    {
        if (url.StartsWith(ownEndpoint, StringComparison.Ordinal)) return;
        var name = EndpointName(url);
        if (name == null) return;
        if (networkName != null)
        {
            try { name = networkName(url, method, name); }
            catch (Exception) { Warn("duckpanel: network_name threw, using default name"); }
        }
        if (!string.IsNullOrEmpty(name)) RecordCall(name, method.ToUpperInvariant(), ms, status);
    }

    private string? screenName;

    /// <summary>Names a URL path as a screen: drops the query and fragment and replaces
    /// id-like segments with <c>*</c>. An empty path is <c>/</c>; null gives an empty string.
    /// Use it as <c>Screen(DuckpanelClient.RouteName(path))</c>.</summary>
    public static string RouteName(string route)
    {
        if (route == null) return "";
        int end = route.IndexOfAny(new[] { '?', '#' });
        var path = end < 0 ? route : route.Substring(0, end);
        if (path.Length == 0) return "/";
        var parts = path.Split('/');
        const string identifier = @"^(?:[0-9]+|[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}|" +
            @"(?=.*[0-9])(?:[0-9A-Fa-f]{12,}|[A-Za-z0-9_-]{16,}))\z";
        for (int i = 0; i < parts.Length; i++)
            if (Regex.IsMatch(parts[i], identifier)) parts[i] = "*";
        return string.Join("/", parts);
    }

    /// <summary>Sets the current screen, sent as given on error reports, and adds a screen crumb.
    /// Keep ids out of the name; use <see cref="RouteName"/> for paths.</summary>
    public void Screen(string name)
    {
        lock (commands)
        {
            if (Post(() => SetScreen(name))) screenBoundaries.Enqueue(acceptedFrames);
        }
    }

    private void SetScreen(string name)
    {
        DrainFrames(changingScreen: true);
        if (string.IsNullOrEmpty(name))
        {
            Warn("duckpanel: screen requires a name");
            return;
        }
        int end = 0;
        for (int count = 0; count < 200 && end < name.Length; count++)
            end += char.IsSurrogatePair(name, end) ? 2 : 1;
        if (end < name.Length) Warn("duckpanel: screen name truncated to 200 characters");
        screenName = name.Substring(0, end);
        if (optedOut) return;
        try { AddCrumb(utcNow().ToUnixTimeMilliseconds(), screenName, null); }
        catch (Exception) { Warn("duckpanel: cannot record screen"); }
    }

    public void OptOut() => SetConsent(true);
    public void OptIn() => SetConsent(false);

    private void SetConsent(bool value) => Persist(() =>
    {
        bool changed = optedOut != value;
        optedOut = value;
        state.OptedOut = value;
        if (changed) nativeConsent?.Invoke(this, !value);
        trail.Clear();
        if (value)
        {
            ClearNative();
            timers.Clear();
            lock (commands) pendingCount = 0;
            ClearWindow();
            ClearPending();
        }
        else if (changed) SaveCurrentRun();
    });

    public void Reset() => Persist(() =>
    {
        ReleaseReports();
        ClearAttachments();
        lock (logRing) logRing.Clear();
        state.DistinctId = state.AnonymousId = Guid.NewGuid().ToString();
        state.Super.Clear();
        state.Groups.Clear();
        session = Guid.NewGuid().ToString();
        lastEvent = null;
        trail.Clear();
        ClearNative();
        SaveCurrentRun();
        PushContext();
    });

    public void Identify(string userId) => Persist(() =>
    {
        if (optedOut) return;
        if (string.IsNullOrEmpty(userId))
        {
            Warn("duckpanel: identify requires a user id");
            return;
        }
        if (userId == state.DistinctId) return;
        state.DistinctId = userId;
        Record("$identify", new Dictionary<string, string?> { ["$anon_distinct_id"] = state.AnonymousId });
    });

    /// <summary>Remembers an account and optionally sets its properties. A null id forgets the account.</summary>
    public void Group(string type, string? id, object? properties = null) => Persist(() =>
    {
        if (optedOut) return;
        if (type == null || !Regex.IsMatch(type, @"^[a-z0-9_]{1,40}\z") ||
            (id != null && (!Validation.ValidName(id) || (state.Groups.Count >= 5 && !state.Groups.ContainsKey(type)))))
        {
            Warn("duckpanel: invalid group or too many group types");
            return;
        }
        if (properties != null)
        {
            // The merged event checks the size and depth of $set, but not its property count.
            if (Validation.Track("$group_set", properties, Warn, group: true) is not JsonValue values) return;
            if (id != null)
            {
                var groups = new Dictionary<string, string>(state.Groups) { [type] = id };
                var update = new Dictionary<string, object> { ["$group_type"] = type, ["$group_id"] = id, ["$set"] = values };
                Record("$group_set", update, groups: groups);
                return;
            }
        }
        if (id == null)
        {
            if (!state.Groups.Remove(type)) return;
        }
        else state.Groups[type] = id;
        SaveCurrentRun();
        PushContext();
    });

    public void SetUserProperties(object properties) => Update("$set", properties);
    public void SetOnce(object properties) => Update("$set_once", properties);

    private void Update(string name, object properties) => Persist(() =>
    {
        if (!optedOut && Properties(properties) is JsonValue values)
            Record(name, new Dictionary<string, JsonValue> { [name] = values });
    }, eventOnly: true);

    public void Increment(string name, double by = 1) => Persist(() =>
    {
        if (optedOut) return;
        if (string.IsNullOrEmpty(name)) Warn("duckpanel: increment requires a property name");
        else Record("$add", new Dictionary<string, object> { ["$add"] = new Dictionary<string, double> { [name] = by } });
    }, eventOnly: true);

    private JsonValue? Properties(object properties)
    {
        if (Wire.Snapshot(properties) is JsonValue value && value.Data is Dictionary<string, object?>) return value;
        Warn("duckpanel: properties must be a JSON object");
        return null;
    }

    private static readonly string[] ReservedProperties =
    {
        "$session_start", "$groups", "$referrer_host", "$utm_source", "$utm_medium",
        "$utm_campaign", "$utm_term", "$utm_content"
    };

    private void DropReserved(Dictionary<string, object?> properties)
    {
        foreach (var key in ReservedProperties)
            if (properties.Remove(key)) Warn($"duckpanel: {key} is reserved, ignored");
    }

    private void Mark(Dictionary<string, object?> properties, string nextSession)
    {
        if (markedSession == nextSession) return;
        properties["$session_start"] = true;
    }

    public void Register(object properties) => Persist(() =>
    {
        if (optedOut || Properties(properties) is not JsonValue values) return;
        var map = (Dictionary<string, object?>)values.Data!;
        DropReserved(map);
        foreach (var property in map) state.Super[property.Key] = property.Value;
    });

    public void Track(string eventName, object? properties = null, object? ttl = null) =>
        Persist(() => { if (!optedOut) Record(eventName, properties ?? new { }, ttl); }, eventOnly: true);

    private void AddReleaseFields(Dictionary<string, object?> props)
    {
        if (!string.IsNullOrEmpty(release)) props["$release"] = Cut(release!);
        if (environment != "production") props["$environment"] = Cut(environment);
    }

    private void Record(string eventName, object properties, object? ttl = null, Dictionary<string, string>? groups = null)
    {
        if (Properties(properties) is not JsonValue caller)
        {
            dirty = true;
            state.Dropped++;
            return;
        }
        var now = utcNow();
        var nextSession = now - lastEvent > TimeSpan.FromMinutes(30) ? Guid.NewGuid().ToString() : session;
        var merged = new Dictionary<string, object?>();
        foreach (var pair in state.Super) merged[pair.Key] = pair.Value;
        foreach (var pair in automatic) merged[pair.Key] = pair.Value;
        AddReleaseFields(merged);
        if (screenName != null) merged["$screen_name"] = screenName;
        merged["$session_id"] = nextSession;
        foreach (var property in (Dictionary<string, object?>)caller.Data!) merged[property.Key] = property.Value;
        DropReserved(merged);
        var accounts = groups ?? state.Groups;
        if (accounts.Count > 0) merged["$groups"] = accounts;
        Mark(merged, nextSession);
        if (Validation.Track(eventName, merged, Warn, group: groups != null) is not JsonValue snapshot)
        {
            dirty = true;
            state.Dropped++;
            return;
        }
        session = nextSession;
        lastEvent = now;
        int? days = lifetime?.EventDays(now);
        if (!eventName.StartsWith("$", StringComparison.Ordinal) && Ttl.Validate(ttl, now, Warn) is Ttl shorter)
            days = Math.Min(days ?? 3650, shorter.EventDays(now));
        long time = now.ToUnixTimeMilliseconds();
        if (groups != null)
        {
            state.Groups = groups;
            SaveCurrentRun();
        }
        AddCrumb(time, eventName, caller);
        Enqueue(Wire.Event(eventName, time, state.DistinctId, snapshot, days));
        markedSession = nextSession;
    }

    private void AddCrumb(long time, string name, JsonValue? data)
    {
        if (trail.Count == 100) trail.Dequeue();
        trail.Enqueue((time, name, data));
        PushContext();
    }
}
