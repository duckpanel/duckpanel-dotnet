# Changelog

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
