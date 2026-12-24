# Duckpanel for Unity

## Quick start

Install from [OpenUPM](https://openupm.com/packages/io.duckpanel.unity/):

```sh
openupm add io.duckpanel.unity
```

Or download `io.duckpanel.unity-0.1.0.tgz` from the
[v0.1.0 release](https://github.com/duckpanel/duckpanel-dotnet/releases/tag/v0.1.0)
and choose **Add package from tarball** in Unity's Package Manager.

Enter your project key in the Inspector to send events to `https://ingest.duckpanel.io`.

Call `DuckpanelUnity.Init` once on the main thread from your own bootstrap.
Use a static method marked `[RuntimeInitializeOnLoadMethod]` or a scene
script like `AnalyticsBootstrap` below. `Init` automatically creates the
internal `DuckpanelBehaviour` component.

```csharp
using Duckpanel;
using Duckpanel.Unity;
using UnityEngine;

public sealed class AnalyticsBootstrap : MonoBehaviour
{
    [SerializeField] string projectKey;

    void Awake()
    {
        var client = DuckpanelUnity.Init(projectKey, new DuckpanelOptions());
        client?.Track("game_started");
    }
}
```

**WebGL** players warn once on initialization and return `null` without
starting capture. A WebGL transport is planned for later.

## Self-hosting

Pass your base URL in `DuckpanelOptions.Endpoint`. The SDK never reads the
environment itself. To use `DUCKPANEL_ENDPOINT`, read it in your app and
replace the quick start's initialization with this call.

```csharp
var client = DuckpanelUnity.Init(projectKey, new DuckpanelOptions
{
    Endpoint = System.Environment.GetEnvironmentVariable("DUCKPANEL_ENDPOINT")
});
if (client == null) return;
```

An omitted, null, empty or whitespace-only endpoint selects the hosted
default (`DuckpanelClient.DefaultEndpoint`).
You can also pass a serialized string field as `Endpoint` and leave it empty for hosted ingest.

Use an absolute HTTP or HTTPS URL without a query or fragment. The SDK
trims trailing slashes and keeps path prefixes. For example,
`https://x.example/duckpanel/` sends batches to
`https://x.example/duckpanel/v1/batch`.

An invalid explicit endpoint leaves the client uninitialised. `Init` returns
`null` and logs this warning. It never falls back to hosted ingest.

```text
duckpanel: invalid endpoint; expected an http(s) base URL without query or fragment
```

Call `Init` again with a valid endpoint to start tracking.

## What the SDK captures

At startup the SDK records `$platform`, `$os`, `$os_version`, `$app_version`
(from `Application.version`), `$device_model` and `$screen` (for example
`1920x1080`) when available. The Editor uses the host platform. The environment
defaults to `development` in the Editor and development builds and `production`
otherwise. Set `AppVersion` or `Environment` to override those defaults.

During play, a GameObject survives scene changes. It saves state under
`Application.persistentDataPath/duckpanel` and requests a flush on pause,
focus loss and quit. Outside Play Mode the object is hidden and unsaved.

Uncaught exceptions from Unity's threaded log are reported as unhandled
and nonfatal. Set `CaptureConsole = true` to include warnings and errors
such as `Debug.LogError`. Set `CaptureErrors = false` to disable error
capture, including the console hook.

Use `DuckpanelOptions.BeforeSend` to edit a report before rate limiting.
Return the dictionary to send it or `null` to discard it. The callback can
run off the main thread, so avoid Unity APIs. Use `string`, `long`, finite
`double`, `bool`, `null`, `IDictionary<string, object?>` or `IList<object?>`.
Unsupported values are removed with one warning per affected report.

## Performance

Unity tracks the active scene as the current screen. WebGL players collect no performance data.

- **Frames and hangs** use the time between consecutive `Update` calls. Pauses, focus loss,
  Editor pauses, the first frame after resuming and time with a debugger attached are excluded.
  A hang is a frame duration only, without a stack trace. Set `DuckpanelOptions.HangThresholdMs`
  to change the threshold (500 ms by default, minimum 250 ms).
- **Scene load** runs from scene activation to the first drawn frame.
- **Cold start** runs from application start to the end of the first frame. Warm starts
  are measured only on iOS and Android.
- **Network** measures only requests sent with `DuckpanelUnity.Send(request)`. Use it in place
  of `request.SendWebRequest()` to get the same operation. The SDK excludes its own endpoint.
  Default names omit queries and replace ID-like path segments with `*`. Set
  `DuckpanelOptions.NetworkName` to a callback taking `(url, method, name)`. Return a safe
  name or return null or an empty string to skip the call. If the callback throws, the SDK
  warns and keeps the default name.

The `AppStart`, `ScreenLoad`, `Frames`, `Hangs` and `Network` switches on
`DuckpanelOptions.Performance` default to true. `PerformanceSampleRate` (0 to 1, default 1)
samples scene loads, frames and network calls per installation.

## Development

From the repository root, run `./scripts/pack-unity.sh` with .NET 11 and
Node.js 24 to build the core DLL and create the tarball in `dist/`.
For local changes, choose **Add package from disk** and select
`unity/io.duckpanel.unity/package.json`. Rebuild after changing the core.
The built DLL is excluded from Git.
