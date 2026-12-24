# Duckpanel .NET core and Unity

## Quick start

Install the .NET Standard 2.1 core from NuGet.

```sh
dotnet add package Duckpanel
```

Supply your project key to send events to `https://ingest.duckpanel.io`.
Initialize once at startup and keep the client for the app's lifetime.
A second call returns the original client and warns.

```csharp
using Duckpanel;

await using var client = DuckpanelClient.Init(projectKey, new DuckpanelOptions());

if (client == null) return;
client.Track("catalog_opened", new { category = "books" });
client.Identify(userId); // After sign-in
client.Track("checkout_started", new { items = 2 }, ttl: new { days = 7 });
await client.FlushAsync();
client.Reset(); // On sign-out
```

The client batches events in the background and saves pending work for retry.
Await disposal at shutdown to flush and save. Use `FlushAsync()` to wait for
a send attempt while the app is running.

For Unity, follow the [Unity guide](https://github.com/duckpanel/duckpanel-dotnet/blob/main/unity/io.duckpanel.unity/README.md)
to install from OpenUPM or from the release tarball.

The SDK reads public properties and ignores fields, so an object with only
public fields sends `{}`. Enum values are sent as their names.

## Code stripping

The Unity package keeps the Duckpanel assembly and all anonymous types in
your game assemblies, including types you never pass to Duckpanel. To let
Unity strip anonymous types, add `DUCKPANEL_STRIP_ANONYMOUS_TYPES` under
Player Settings → Scripting Define Symbols. Duckpanel itself stays protected.

We recommend `Dictionary<string, object>` for event properties. At Medium
or High stripping, protect the getters of your own named classes with
`[Preserve]` or a `link.xml` entry.

If an object has nonpublic fields but no readable public properties, the SDK sends
it as `{}` and logs this warning once per process. Stripping may have
removed the getters.

```text
duckpanel: an object's properties were removed by code stripping; pass a Dictionary<string, object> or keep the type in link.xml
```

## Self-hosting

Pass your base URL in `DuckpanelOptions.Endpoint`. The SDK never reads the
environment itself. To use `DUCKPANEL_ENDPOINT`, read it in your app and
replace the quick start's initialization with this call.

```csharp
await using var client = DuckpanelClient.Init(projectKey, new DuckpanelOptions
{
    Endpoint = System.Environment.GetEnvironmentVariable("DUCKPANEL_ENDPOINT")
});
if (client == null) return;
```

An omitted, null, empty or whitespace-only endpoint selects the hosted
default (`DuckpanelClient.DefaultEndpoint`).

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

## Offline storage

For each queued event, the SDK appends one compact JSON line to
`<state file>.journal` and flushes it to the operating system before returning.
It combines a burst of events into one full snapshot about 100 ms after the
last `Track` call, then clears the journal. All other saves happen immediately,
including identity and consent changes, batch updates, flushes and disposal.

A hard kill loses no completed write. On restart, the SDK replays events
missing from the snapshot. It ignores a torn final line and trims it before
the next append. The SDK doesn't call `fsync`, so a power cut may lose about
100 ms of tracked events.

## Event lifetime

Set `DuckpanelOptions.Ttl` to `new { months = 1 }` for a one-month default.
Omit both lifetime settings to use project retention alone. A lifetime can
only shorten retention. Use nonnegative whole months, weeks or days totaling
1–3650 days. Months follow the UTC calendar. The shorter of the default and
event lifetime wins, so checkout events above get seven days. Events starting
with `$` use only the default.

## Opt out and back in

Set `OptOutByDefault = true` during initialization to start with tracking
disabled until consent. The SDK remembers the user's choice.

```csharp
client.OptOut();
bool optedOut = client.HasOptedOut();
// When the user chooses to resume tracking
client.OptIn();
```

## Custom timings

Call `client.Time("checkout")` before an operation and `client.TimeEnd("checkout", new { cart = 3 })`
when it finishes. The SDK sends `$timing` with the name and elapsed milliseconds, rounded to the nearest
millisecond with halves rounded up. Changes to the wall clock do not affect the measurement.

Use names of 1 to 255 Unicode code points. Starting the same name again restarts it. Up to 100 timers
can run at once. Timings over 24 hours and events with caller keys starting with `$` are dropped.
Timings use the client’s default lifetime and omit registered properties and error breadcrumbs.
Opting out clears running timers. Resetting identity keeps them.

## Performance options

Use `DuckpanelOptions.Performance` to switch off `AppStart`, `ScreenLoad`, `Hangs`, `Frames` or
`Network`. All default to true. `PerformanceSampleRate` (0 to 1, default 1) samples screen loads,
frames and network calls using a random value saved per installation. The headless core has no
automatic collectors. These settings leave custom timings unchanged.

Unity can also attach [screenshots](unity/io.duckpanel.unity/README.md#screenshots)
and [device logs](unity/io.duckpanel.unity/README.md#device-logs) to exception reports.
Both are off by default.

In Unity, the active scene sets the screen. The SDK measures startup, scene loads, frames
and hangs. Use `DuckpanelUnity.Send(request)` for network measurements. See the
[Unity performance guide](unity/io.duckpanel.unity/README.md#performance) for
`HangThresholdMs`, `NetworkName` and platform limits.

## Screens

Call `client.Screen("Order details")` when the view changes. The SDK adds the name to the error trail
and includes it as `$screen_name` on subsequent error reports. Use a stable name without personal data.
Names are limited to 200 Unicode code points. Empty names are ignored.

For apps that route by URL or path, `RouteName` removes the query and fragment and replaces ID-like
path segments with `*`.

```csharp
client.Screen(DuckpanelClient.RouteName("/orders/8841?tab=items")); // /orders/*
```

## Capture errors

Set `DuckpanelOptions.BeforeSend` to edit a report before rate limiting.
Return the edited dictionary to send it or `null` to discard it.
Values can be `string`, `long`, finite `double`, `bool`, `null`,
`IDictionary<string, object?>` or `IList<object?>`. The SDK removes
unsupported values and logs one warning per affected report.

Call `CaptureError` from your exception handler. Keep sensitive data out of
messages and context. Set `CaptureErrors = false` to disable capture.

```csharp
catch (Exception error)
{
    client.CaptureError(error, new { operation = "checkout" });
    throw;
}
```

## Native crashes

Install the Unity package from OpenUPM or choose **Add package from tarball**.
A Git URL is unsupported. Git lacks both `Duckpanel.dll` and `libduckpanel.dylib`.
Without the dylib, the SDK warns once (`duckpanel: native crash capture unavailable`)
and continues without native capture or hang errors.

On macOS players, the plugin records SIGSEGV, SIGBUS, SIGILL, SIGFPE,
SIGTRAP, SIGABRT and SIGSYS. The SDK reports the crash on the next launch.
On Mono, a managed null reference never becomes a native report.
Unity logs uncaught exceptions and the managed hook reports them.
A debugger can intercept a signal. Test crashes with the debugger detached.
A crash reporter installed later can replace the handler. Duckpanel misses
the crash unless that reporter forwards the signal.

Native crashes and hangs include no screenshot or game log.
Native capture does not yet support iOS, Android, Windows or Linux.

The error's message is sent as it is. To remove anything private from it, edit `$error_message` in `BeforeSend`.

## Hang errors

On macOS players only, the SDK samples the main thread after
`HangErrorMs` (default 2000 ms). It skips sampling under a debugger.
Mono supplies method names on the device.
If the game resumes, the SDK reports a nonfatal `Hang`.
If the player dies during the freeze, the next launch reports a fatal
`Hang` unless a native crash takes precedence.

Set `HangErrorMs = 0` to keep only the `$hang` duration.
Set `Performance.Hangs = false` to stop both.

## Readable native crashes

IL2CPP is tested on macOS arm64. Crash and hang reports contain only
native frames under IL2CPP. There are no method names on the device.
Duckpanel names game methods only after the build step uploads `GameAssembly.dSYM`.

Set `DUCKPANEL_UPLOAD_TOKEN` in the Unity build environment.
After a macOS player build, the Editor uploads the DWARF files from
dSYM bundles in the build and backup folders. It also uploads
`UnityPlayer.dSYM` only when its UUID matches the player.
Allow about 400 MB per player variant (Mono or IL2CPP, architecture,
development build), sent once each. IL2CPP builds add `GameAssembly.dSYM`,
about 370 MB per build.

`DUCKPANEL_URL` defaults to `https://ingest.duckpanel.io`.
Without a token, the build skips uploads. Set `DUCKPANEL_UPLOAD_SYMBOLS=false`
to skip them even with a token. Upload failures warn and the build continues.

## Exit records

macOS has no exit records.

## Conformance

Meets duckpanel contract 1.3. See the [rule report](https://github.com/duckpanel/duckpanel-dotnet/blob/main/docs/conformance/contract-1.3.txt).
The headless core has no shell lifecycle callbacks or browser beacons.
Run `./scripts/unity-player-test.sh` to test crash and hang capture in a macOS Mono player.
Run `TEST_BACKEND=il2cpp ./scripts/unity-player-test.sh` for IL2CPP on macOS arm64.

## Development

Run `./scripts/check.sh` with
.NET 11, Node.js 24, Python 3 and Unity 6000.7.1f1 on macOS to repeat the
local checks, including package verification and headless EditMode tests.

Run `./scripts/native-test.sh` to check the crash handler, chaining and sampler on arm64 and x86_64 (via Rosetta). It runs outside the gate because it leaves crash reports in `~/Library/Logs/DiagnosticReports`.
