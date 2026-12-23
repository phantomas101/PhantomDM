# PhantomDM — Project Status

Last updated: 2026-12-22 (Phase 1)

## Environment used for Phase 1

- Built and tested on Linux (Ubuntu 24.04, x64) — **not** on Windows.
  Nothing in this phase has been run on Windows yet; WPF UI, installer,
  system tray, and browser integration must be verified on a Windows 10/11
  machine in their phases.
- .NET SDK **10.0.405** (runtime 10.0.16), installed locally from the
  official Microsoft distribution. Note: the official `dotnet-install.sh`
  script downloaded the correct archive but extraction hit this machine's
  per-command write limit partway through; extraction was completed in
  chunks from the same official archive, then verified with `dotnet --info`.
- Packages: Microsoft.Data.Sqlite 10.0.16,
  Microsoft.Extensions.Logging.Abstractions 10.0.16, xUnit 2.9.3,
  Microsoft.NET.Test.Sdk 18.13.0, xunit.runner.visualstudio 4.0.2.

## Completed (Phase 1: foundation + download engine + tests)

- Solution layout: Domain / Shared / Application / DownloadEngine /
  Infrastructure / Cli + Tests. No WPF project yet (Phase 2 by agreement).
- URL probing (HEAD + 1-byte Range fallback): size, Range support, ETag,
  Last-Modified, final URL after redirects, suggested file name from
  Content-Disposition or URL.
- Segmented Range downloading (1/2/4/8/16/32/64 connections, default 8),
  `.part` file with per-segment offsets, streaming I/O with pooled buffers,
  64-bit sizes, Arabic/Unicode file names, Windows-safe name sanitizing.
- Single-stream fallback for no-Range servers and unknown/chunked lengths.
- Pause/resume/cancel/retry via CancellationToken; segment state persisted
  to SQLite as bytes are flushed to disk; resume works from a fresh engine
  instance (simulating program restart) and validates size/ETag/
  Last-Modified, refusing to merge a changed remote file.
- Bounded retries with exponential backoff + jitter and `Retry-After`
  support; typed errors for HTTP statuses (403/404/429/5xx), hash mismatch,
  and changed remote files. No swallowed exceptions in engine paths.
- Final rename only after all ranges complete and size matches; optional
  SHA-256 verification keeps the `.part` file on mismatch.
- Throttled progress events with smoothed speed + ETA; structured logging
  that records host/status only (never full URLs, cookies, or credentials).
- SQLite schema (idempotent creation, WAL): Downloads, DownloadSegments,
  Categories (7 built-ins seeded), Settings, plus DownloadHistory /
  SchedulerTasks / BrowserSettings tables reserved for later phases.
- CLI harness: `probe`, `download`, `resume`, `list`; Ctrl+C pauses cleanly.
- README.md, BUILD.md, docs/ARCHITECTURE.md, this file.

## Tested

- `dotnet build PhantomDM.sln` — succeeded, 0 warnings, 0 errors
  (.NET SDK 10.0.405).
- `dotnet test PhantomDM.sln` — **Passed: total 22, succeeded 22,
  failed 0, skipped 0** (run twice with the same result; ~3 s per run).
  The tests run against an **in-process HTTP simulation**
  (`SimulatedHttpServer`, an `HttpMessageHandler`) rather than a socket
  server: the Linux development sandbox used for Phase 1 blocks direct TCP
  connections from the test process, so a loopback raw-TCP server could not
  be reached there at all (an earlier raw-TCP version of the suite failed
  11/22 for exactly that transport reason, before any engine code ran).
  The simulation reproduces the server behaviors under test — Range/206,
  HEAD, chunked bodies without Content-Length, per-chunk delays honoring
  cancellation, redirects, 404, and 503 with Retry-After — with no sockets
  and no external network. It verifies HTTP semantics and engine state
  handling, **not** real socket behavior; verification over a real network
  comes with the Windows trial and later phases.
  The tests cover:
  single-connection download (SHA-256 match), multi-segment download
  (SHA-256 match + parallel range offsets), no-Range fallback, pause then
  resume with a new engine requesting ranges beyond byte zero, changed-file
  rejection on resume, retry after HTTP 503 with Retry-After, HTTP 404
  failure, Arabic file name via Content-Disposition, chunked response
  without Content-Length, SHA-256 mismatch handling, redirect probing,
  repository category seeding/settings, file-name sanitizing, and category
  classification.
- CLI smoke check (no network): `--help` printed usage (exit 0) and
  `list --db <empty path>` created a fresh SQLite database and reported
  "No downloads recorded yet." (exit 0).

## Not done yet (later phases)

- Phase 2: WPF UI (main window, add-download dialog, details + speed graph,
  Arabic/English RTL, light/dark themes).
- Phase 3: queue management UI, speed limiter, search, settings window,
  system tray, scheduler, import/export.
- Phase 4: browser extensions (Chrome/Edge/Firefox) + Native Messaging host
  + link grabber.
- Phase 5: media detection / legal HLS-DASH downloads, notifications.
- Phase 6: self-contained publish, installer, update service, user guide,
  changelog, Windows verification.

## Known limitations of Phase 1

- Not run on Windows; Windows-specific behavior (paths, tray, installer)
  is unverified.
- Engine tests use an in-process HTTP simulation (see "Tested" above);
  real-socket/network behavior against live servers is not yet verified.
- Resume of a download whose server does not support Range restarts from
  zero (by necessity) and logs a warning.
- If a `.part` file is truncated externally, claimed progress is clamped to
  the on-disk length; bytes inside a pre-sized `.part` cannot be individually
  verified without a hash, so providing `--sha256` is recommended for
  critical files.
- No speed limiter, queue orchestration, or scheduler logic yet (schema and
  fields exist; behavior is Phase 3).
- One download at a time per engine call; concurrent-download orchestration
  is Phase 3.

## Build / run commands

```bash
dotnet build PhantomDM.sln
dotnet test PhantomDM.sln
dotnet run --project src/PhantomDM.Cli -- probe <url>
dotnet run --project src/PhantomDM.Cli -- download <url> --out <dir> --connections 8
dotnet run --project src/PhantomDM.Cli -- list
dotnet run --project src/PhantomDM.Cli -- resume <download-id>
```

## Next step

Phase 2: create the WPF application (`PhantomDM.App`, MVVM) on top of the
existing engine contracts, then verify it on Ahmed Ali's Windows 10 PC.
