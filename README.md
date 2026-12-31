# Duckpanel .NET core and Unity

The official .NET and Unity SDK for [duckpanel](https://duckpanel.io), simple and affordable product analytics.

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

## Releases

Plain .NET has no default release. The `Release` option always wins.
When a release is available, ordinary events, performance events and errors
carry `$release`. Errors always include `$environment`. Other events include
it only when `Environment` differs from `production`.

At build time the Unity package stamps `<Version> (<build number>)` from
Player Settings. It uses Bundle Version Code on Android and Build number
on iOS, tvOS and macOS. Windows, Linux, WebGL and Editor Play Mode have
no default release. Set `Release` to supply one. WebGL capture is currently
disabled.

Do not commit `Assets/DuckpanelGeneratedRelease`. The package removes this
temporary folder after the build. If a batch-mode build fails, the Editor
removes it the next time it opens.

### Release registration after a Unity build

After a successful player build, the Unity Editor registers the release
on every target. Development builds are never registered. The Editor sends
the name and, when known, the commit, branch and repository so the server
knows the release and its commit before the first event arrives.

Set `DUCKPANEL_UPLOAD_TOKEN` in the environment of the Editor or build
machine. Use the same token as for symbol upload. In CI and Unity Build
Automation, set it as a secret environment variable for the build job.
Never commit it. Without a token, the Editor skips registration and writes
one line to the build log. For self-hosting, set `DUCKPANEL_URL` as for
symbol upload. `DUCKPANEL_UPLOAD_SYMBOLS=false` turns off only symbol upload.
If the commit upload fails, the Editor logs a warning and tries plain
registration with a 10-second timeout.

With an upload token and a project tracked by Git, the Editor also sends
commits since the last registered release on the branch. It sends commit
IDs, author names and email addresses, times, messages (up to 4,000
characters) and changed file names. It never sends file contents or diffs.
The server keeps only a hash of each email address. Set
`DUCKPANEL_UPLOAD_COMMITS=false` to skip the list. A commit upload failure
never fails the build.

The Editor registers the name in `DUCKPANEL_RELEASE` if set in the build
environment. Otherwise it uses `<Version> (<build number>)` on Android,
iOS, tvOS and macOS when a build number is available. It uses Version
alone on Windows, Linux and other targets or when the build number is
missing. If your game sets `Release`, set `DUCKPANEL_RELEASE` to the same
text so the registered name matches what the game sends.

On iOS, Unity registers the release when it writes the Xcode project.
It cannot see a build number changed later in Xcode for the archive.
Change the number in Unity or set `DUCKPANEL_RELEASE` to the final
`<Version> (<build number>)` when building from Unity.

The Editor reads the commit, branch and repository from `git` when Git
tracks the project folder, even in a subfolder of a larger repository.
For missing values it checks CI variables such as `GITHUB_SHA`,
`CI_COMMIT_SHA`, `GITHUB_HEAD_REF` and `CI_COMMIT_BRANCH`. It leaves out
anything still unknown.

## Groups

Use `Group(type, id, properties)` to associate events with an account.

```csharp
client.Group("team", "team_42", new { plan = "pro" });
```

Use 1–40 characters from `a-z`, `0-9` and `_` for the type and 1–255 characters
for the ID. The SDK remembers one ID per type across launches, up to five
types. It includes `$groups` on ordinary events and errors and omits it from
performance events.

Properties are optional. Supplying them sends a `$group_set` event.
`Track("$group_set")` is refused. Call `Group(type, null)` to forget one
type or `Reset()` to forget all groups. The SDK ignores `Group` while opted out.

## Event properties

After `client.Screen("Checkout")`, every ordinary event carries the current
screen as `$screen_name`. The first event queued in each session carries
`$session_start`.

The SDK warns and drops reserved properties passed to `Track` or `Register`.
These are `$session_start`, `$groups`, `$referrer_host` and the `$utm_*` fields
`$utm_source`, `$utm_medium`, `$utm_campaign`, `$utm_term` and `$utm_content`.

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
A Git URL is unsupported. Git lacks `Duckpanel.dll`, `libduckpanel.dylib`,
`Plugins/iOS/duckpanel_native.c` and `Plugins/Android/duckpanel_native.c`.
Without the dylib, a macOS player warns once (`duckpanel: native crash capture unavailable`)
and continues without native capture or hang errors.
Without the C source, an iOS build fails to link with undefined `dp_` symbols.

On macOS and iOS players, the plugin records SIGSEGV, SIGBUS, SIGILL, SIGFPE,
SIGTRAP, SIGABRT and SIGSYS. The SDK reports the crash on the next launch.
A managed null reference never becomes a native report, on Mono or IL2CPP.
Unity logs uncaught exceptions and the managed hook reports them.
A debugger can intercept a signal. Test crashes with the debugger detached.
A crash reporter installed later can replace the handler. Duckpanel misses
the crash unless that reporter forwards the signal.

Native crashes and hangs include no screenshot or game log.
Native capture does not yet support Windows or Linux.

Android players support native crashes with IL2CPP on arm64. Mono on Android
is unsupported. On the next launch, the SDK builds one report per crash.
The SDK does not report crashes that happen before you call `Init`.
On Android 12 and later, it uses Android's crash record (the tombstone).
On older versions, or if Android has no usable record, it uses the record
saved by the SDK's own crash handler. Below Android 12, that record has
shorter stacks for crashes on worker threads, and an abort shows `Abort` as
its message. The text a game passes to the abort appears on Android 12 and
later. If the SDK's handler saved nothing, Android 11 still gives one report
from its exit record, without a stack.

The report includes absolute addresses and each library's base address so
the server can calculate the offset within the library. It also includes
the library's build ID when available.
Only `libil2cpp.so` and other `.so` files your game ships
count as app code. Unity engine and system libraries are excluded.

Android testing covered only two arm64 emulators: Android 11 (API 30) and
Android 17 (API 37). We haven't tested on physical devices, on Android 12
to 16, or on versions older than Android 11. We couldn't verify ANR or
low-memory exits on the emulators.

iOS is tested in the simulator only, not yet on a device.
iOS players store pending reports under `Application.persistentDataPath`,
which is the app's Documents folder. If the app shares its Documents folder in Files,
users can see the `duckpanel` folder there.

The error's message is sent as it is. To remove anything private from it, edit `$error_message` in `BeforeSend`.

## Hang errors

On macOS and iOS players, the SDK samples the main thread after
`HangErrorMs` (default 2000 ms). It skips sampling under a debugger.
Mono supplies method names on the device. Under IL2CPP, which iOS always uses,
hang stacks contain native frames only.
If the game resumes, the SDK reports a nonfatal `Hang`.
If the player dies during the freeze, the next launch reports a fatal
`Hang` unless a native crash takes precedence.

Set `HangErrorMs = 0` to keep only the `$hang` duration.
Set `Performance.Hangs = false` to stop both.

### Android

Android IL2CPP players on arm64 report hang errors too. Other Android
architectures send hang durations (`$hang`) only.

A hang report on Android contains:

- the screen and breadcrumbs from the time of the hang,
- the hang's duration,
- a native stack of the main thread.

As on macOS and iOS, a hang the game recovers from is nonfatal, and a hang the
player dies in is reported as fatal on the next launch. If Android recorded an
ANR or a native crash for that run, the SDK reports that instead.

The stack doesn't name the C# method that hung. It usually shows only
whether the main thread was busy, or sleeping or waiting, and the IL2CPP
frames around it. So most busy-loop hangs fall into a few issues, and so do
most hangs on a sleep or a lock. Use the screen and the breadcrumbs to tell
them apart.

To take the stack, the SDK sends `SIGURG` to the main thread after
`HangErrorMs`, at most once per hang. It skips this if the game already
handles `SIGURG`, and under a debugger. In native code on the main thread,
the signal can make a sleep or a wait with a timeout, such as `nanosleep` or
`poll`, return early with `EINTR`. Code that retries on `EINTR` is not
affected. `Thread.Sleep` and `Monitor.Wait` are not cut short.

## Readable native crashes

On macOS arm64 and in the iOS simulator, IL2CPP crash and hang reports
contain only native frames. There are no method names on the device.
On macOS, Duckpanel names game methods only after the build step uploads `GameAssembly.dSYM`.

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
Uploads have been tested only over HTTP to a local server, not yet over HTTPS.

### Android

Unity 6 creates no `symbols.zip` by default. Open **Build Profiles** (or
**Build Settings**) → **Android** → **Debug Symbols**. Choose **Public**
or **Full** and set the format to **Zip**.

The build step uses the same `DUCKPANEL_UPLOAD_TOKEN`, `DUCKPANEL_URL` and
`DUCKPANEL_UPLOAD_SYMBOLS` settings as on macOS. With uploads enabled,
it uploads the libraries from the zip by build ID after an Android build.
If the zip is missing, it warns once and names the **Debug Symbols** setting.
Duckpanel leaves **Debug Symbols** alone. When the line map is on, it changes
the IL2CPP arguments for one build and then restores them.

For exported Gradle projects or CI builds, upload symbols with the Duckpanel CLI.
When you export a Gradle project with uploads enabled, the build step prints
a one-line reminder to use the CLI.

### iOS

Unity cannot upload iOS symbols itself, because Xcode creates the dSYMs.
When `DUCKPANEL_UPLOAD_TOKEN` is set in the Unity build environment and
`DUCKPANEL_UPLOAD_SYMBOLS` is not `false`, the iOS build adds a Run Script phase
named **Upload dSYMs to duckpanel** to the `Unity-iPhone` target. It copies
`Duckpanel/upload-symbols.sh` into the Xcode project. The phase runs that script with
`DUCKPANEL_URL` (or the default), quoted in the phase. Otherwise the build adds nothing.

- The token is never written into the Xcode project or the build log.
  The phase reads `DUCKPANEL_UPLOAD_TOKEN` from Xcode's environment when Xcode builds,
  so start Xcode or `xcodebuild` from an environment that has it. curl reads it from a
  private temporary file that the script deletes when it exits.
- `DUCKPANEL_UPLOAD_SYMBOLS=false` turns the upload off both when Unity builds and when Xcode builds.
- Without a token in Xcode's environment, the phase logs one line and uploads nothing.
- The phase sends dSYMs and the optional line map to its URL and never fails the build.
- Uploads have been tested only over HTTP to a local server, not yet over HTTPS.
- Debug configurations usually create no dSYMs. Upload from Release builds.
- Building again into the same Xcode project keeps the existing phase and its URL.
  To change the URL, remove the phase and build again.
- The phase does not work when **User Script Sandboxing** is on. Turn it off for the
  `Unity-iPhone` target, or upload with the duckpanel CLI.
- To remove the upload, delete the phase in Xcode, or set `DUCKPANEL_UPLOAD_SYMBOLS=false`.

### C# file and line numbers (IL2CPP)

With a line map, game frames in crash and hang reports look like
`Type.Method (Assets/File.cs:line)`. Issues regroup once when the first map
arrives for an app because C# names replace C++ names.

With symbol uploads enabled, Unity 6 (6000.0) and newer generate the map
by default. On Unity 2021.3 and 2022.3, set `DUCKPANEL_UPLOAD_LINE_MAP=true`
to opt in. Both versions are untested. Without a token, Duckpanel adds no
flag and uploads nothing. Set `DUCKPANEL_UPLOAD_LINE_MAP=false` in both the
Unity and Xcode environments to disable the feature in both steps.

On macOS, Android and iOS, Duckpanel adds `--emit-source-mapping` to the
additional IL2CPP arguments in Player Settings for one build. It skips this
if the flag is present or IL2CPP stack traces already include files and lines.
Look for `duckpanel: IL2CPP line map on (--emit-source-mapping added for this build)`.

Duckpanel restores the exact original arguments after the build. If another
tool changed them, it leaves them alone and warns once. After a failure,
it can restore them when the Editor becomes idle, saves scripts, reloads
the domain or quits. We tested failure followed by quit or script save in
batch mode only. We haven't tested failed or cancelled interactive builds.

The first build after turning the flag on or off recompiles all IL2CPP C++
once per machine. Later builds are incremental. The Xcode project grows by
about 4 MB. Shipped sizes were effectively unchanged in our tests. The macOS
and iOS apps stayed the same size and the APK grew by 8 bytes.

IL2CPP writes `Symbols/LineNumberMappings.json`. Duckpanel uploads a map
only when it enabled source mapping for this build, the project already
sets `--emit-source-mapping`, or IL2CPP stack traces already include files
and lines (IL2CPP writes the map for those builds too).

- On macOS, the Editor uploads it once per `GameAssembly.dylib` UUID.
- On Android, it uploads it once per `libil2cpp.so` build ID (one per ABI)
  from the symbols zip.
- On iOS, the Xcode Run Script uploads it after the dSYMs, once per
  `UnityFramework` UUID. It needs the framework dSYM.

Missing or stale maps and upload errors don't fail the build. The Editor
warns if it expects a map and finds no current one. The Xcode phase skips
maps left from an earlier Unity build by checking the SHA-256 recorded
during export. Uploads retry HTTP 429 once. HTTP 401, 409
or 503 logs a warning and stops uploads for that run.

#### Exported Gradle projects and CI without the Editor upload step

Gradle exports use the same flag. The CLI reminder includes the map path
when this build generated the map and map uploads are enabled. The CLI has no line map
option yet. Upload native symbols as usual, then use the map from that build.

Set `map` to the file path and repeat the following for each lowercase `id`.
On Android, run `llvm-readelf -n libil2cpp.so` for each ABI and copy the GNU
build ID. On macOS or iOS, run `dwarfdump --uuid GameAssembly.dylib` or
`dwarfdump --uuid UnityFramework.framework.dSYM` and keep the UUID hyphens.

Hash the uncompressed map. The GET returns 200 if it's already there.
Only a 404 calls for a PUT. The PUT sends gzip data and returns 200 or 202.

```sh
(
    set -eu
    umask 077
    url=${DUCKPANEL_URL:-https://ingest.duckpanel.io}
    url=${url%/}
    temp=$(mktemp -d)
    trap 'rm -rf "$temp"' EXIT
    auth=$temp/auth
    printf 'Authorization: Bearer %s\n' "${DUCKPANEL_UPLOAD_TOKEN:?}" > "$auth"
    hash=$(shasum -a 256 < "$map")
    hash=${hash%% *}
    http_code_result=$(curl -q -sS --connect-timeout 30 --max-time 1800 -o "$temp/body" -D "$temp/headers" \
        -w '%{http_code}' -H "@$auth" "$url/v1/symbols/check?fingerprint=$hash&debug_id=${id:?}")
    if [ "$http_code_result" = 404 ]; then
        http_code_result=$(gzip -c "$map" | curl -q -sS --connect-timeout 30 --max-time 1800 -o "$temp/body" \
            -D "$temp/headers" -w '%{http_code}' -H "@$auth" -H 'Content-Encoding: gzip' \
            -H 'Content-Type: application/octet-stream' -H 'Expect:' -T - \
            "$url/v1/symbols?name=LineNumberMappings.json&fingerprint=$hash&debug_id=$id")
    fi
    echo "HTTP $http_code_result"
)
```

## Exit records

On Android 11 and later, the SDK checks Android's exit record on the next
launch to find out why the previous run ended. It reports each error once.
Examples include a Java crash, an app that stopped responding (ANR) or Android closing the
game to free memory.

Exit records require Unity's built-in Android JNI module
(`com.unity.modules.androidjni`). Without it, the SDK logs one warning
naming the module. Native crash capture still works through the SDK's own handler.

macOS and iOS players have no exit records.

## Conformance

Meets duckpanel contract 1.3. See the [rule report](https://github.com/duckpanel/duckpanel-dotnet/blob/main/docs/conformance/contract-1.3.txt).
The headless core has no shell lifecycle callbacks or browser beacons.
Run `./scripts/unity-player-test.sh` to test crash and hang capture in a macOS Mono player.
Run `TEST_BACKEND=il2cpp ./scripts/unity-player-test.sh` for IL2CPP on macOS arm64.
Run `./scripts/unity-ios-sim-test.sh` to test them in an iOS simulator player.

## Development

Run `./scripts/check.sh` with
.NET 11, Node.js 24, Python 3 and Unity 6000.7.1f1 on macOS to repeat the
local checks, including package verification and headless EditMode tests.

Run `./scripts/native-test.sh` to check the crash handler, chaining and sampler on arm64 and x86_64 (via Rosetta). It runs outside the gate because it leaves crash reports in `~/Library/Logs/DiagnosticReports`.
