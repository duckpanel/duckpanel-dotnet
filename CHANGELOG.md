# Changelog

## 0.2.0 (2026-12-31)

This release moves the .NET core and Unity package to contract 1.3. You can time your own operations, name the current screen, attach accounts to events with groups, and have every event carry its release and environment. Unity players get a default release, native crash and hang reports on more platforms, optional screenshots and logs, and release registration after a build. Errors that had no release now carry one, so release-based views may split from earlier builds. The details follow.

- Unity release registration now includes commits since the last registered
  release on the branch. Set `DUCKPANEL_UPLOAD_COMMITS=false` to opt out.

- After a non-development player build, the Unity Editor now registers the
  release and any known commit if `DUCKPANEL_UPLOAD_TOKEN` is set.
  `DUCKPANEL_RELEASE` overrides the registered name.
- **Notable** — Unity players on Android, iOS, tvOS and macOS now get a
  default release. Errors that previously had no release now carry one.
  Release-based views and regressions may split from earlier builds.
- Ordinary and performance events now include the release when available
  and the environment outside production. The Unity Editor and development
  builds now tag both with `$environment: development` by default.
- `Group` remembers accounts across launches and adds `$groups` to ordinary
  events and errors. Use `Group` with properties to send `$group_set`.
- Ordinary events now include the current screen after `Screen`. The first
  event of each session carries `$session_start`.
- `Track` and `Register` now warn and drop reserved session, group, referrer
  and UTM properties. `Track("$group_set")` is refused.
- Android builds no longer re-upload an IL2CPP line map the server already has.
- Reports sent on a later launch now use only the earlier run's release, app
  version, environment, session, screen and breadcrumbs. Missing values are
  left out. If no breadcrumbs were saved, the report sends an empty list.
- **Notable** — Android players (IL2CPP, arm64) now report native crashes on
  the next launch. The SDK uses Android's crash record on Android 12 and later
  when available. Otherwise it uses its own handler. Tested only on the
  Android 11 and Android 17 arm64 emulators.
- Android IL2CPP players on arm64 now report hang errors after `HangErrorMs`
  (default 2000 ms), with the main thread's native stack. The stack doesn't
  name the C# method, so most busy hangs group into a few issues. Set
  `HangErrorMs = 0` to send hang durations only. Tested on the same two
  emulators.
- On Android 11 and later, players with Unity's Android JNI module now report
  exit reasons such as Java crashes.
- Android builds can upload libraries from `symbols.zip` by build ID with
  `DUCKPANEL_UPLOAD_TOKEN`. In Android **Debug Symbols**, choose **Public**
  or **Full** and **Zip**. Unity 6 leaves symbols off by default.

- **Changed** — Enum property values used to be sent as `{}`. The SDK now sends
  the name as a string, or the number as text for an unnamed value.

- **Fixed** — Unity dropped events when managed code stripping was Low, Medium or High.
  In Unity 6 and 2022.3, the default levels (Minimal for IL2CPP and Disabled for Mono)
  were unaffected. Other versions were not checked. Check Player
  Settings → Managed Stripping Level or use the workaround below.
  The package now keeps the Duckpanel assembly and the game's anonymous types.
  This also prevents anonymous event properties from disappearing at Medium or High.
  Set `DUCKPANEL_STRIP_ANONYMOUS_TYPES` to let Unity strip anonymous types.
  The SDK warns once per process if an object has nonpublic fields but no readable public properties:
  `duckpanel: an object's properties were removed by code stripping; pass a Dictionary<string, object> or keep the type in link.xml`
  If you use 0.1.0, add `Assets/link.xml` with the following content until you update:
  `<linker><assembly fullname="Duckpanel" preserve="all"/></linker>`

- Unity IL2CPP is tested on macOS arm64. Crash and hang frames are native only,
  with no method names on the device. Duckpanel names game methods only after
  the build step uploads `GameAssembly.dSYM`.

- **Notable** — iOS players now report native crashes on the next launch, and hang errors.
  The package ships the plugin as C source in `Plugins/iOS`. iOS is tested in the simulator only.
- iOS builds add an Xcode Run Script phase that uploads the build's dSYMs when
  `DUCKPANEL_UPLOAD_TOKEN` is set. The token is read from Xcode's environment and is never written to the project or the log.
- A UnityPlayer.dSYM found in several folders is uploaded once.

- **Notable** — Unity now includes a universal macOS plugin that reports native player crashes on the next launch.
- Set `HangErrorMs` to control hang errors in macOS players. It defaults to 2000 ms. Zero disables hang errors.
- Unity can upload debug symbols after macOS player builds when `DUCKPANEL_UPLOAD_TOKEN` is set.

- Unity can attach masked screenshots and recent game logs to exception reports.
  Both are off by default.

- Unity tracks the active scene and measures startup, scene loads, frames and hang durations.
- Measure UnityWebRequest calls with `DuckpanelUnity.Send` and customize endpoint names with `NetworkName`.
- Measure custom timings with `Time` and `TimeEnd`. `Track` now refuses the SDK’s
  reserved performance event names.
- Set the current screen with `Screen` and normalize paths with `RouteName`.
  Error reports include `$mechanism` and, when known, `$screen_name`.
- Stack frames omit unknown source fields. When source locations are unavailable,
  `dotnet` frames can reference `$modules` for symbolication.
- Configure performance collection with `Performance` and `PerformanceSampleRate`.

## 0.1.0 (2026-12-21)

- The .NET Standard 2.1 core supports gzip delivery, offline storage and
  retries without runtime package dependencies.
- The SDK supports identity, consent, event lifetimes and manual exception
  capture. `BeforeSend` accepts and returns `IDictionary<string, object?>`.
- The core journals each queued event and writes a snapshot about 100 ms
  after the last track in a burst.
- Under contract 1.2, a missing, null, empty or whitespace-only endpoint
  uses `https://ingest.duckpanel.io`. The SDK exposes this default as a
  constant and never reads the endpoint from the environment implicitly.
- An explicit endpoint must be an absolute HTTP or HTTPS URL without a
  query or fragment. The SDK trims trailing slashes, keeps any path and
  sends batches to `<endpoint>/v1/batch?key=…`.
- An invalid endpoint triggers the warning `duckpanel: invalid endpoint; expected an http(s) base URL without query or fragment`.
  The client stays uninitialised and sends nothing until a valid init.
