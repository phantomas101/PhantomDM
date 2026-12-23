# PhantomDM

An original, professional download manager for Windows, built with C# and
.NET 10. PhantomDM performs segmented (multi-connection) downloads with
pause/resume that survives restarts, a download queue, categories, a speed
limiter, scheduling, and browser integration — with an Arabic/English UI.

**Current status: Phases 1-6 are implemented** — engine, WPF UI
(Arabic/English RTL, light/dark), queue, speed limiter, scheduler, tray,
settings, search, import/export, hash verification, Chrome/Edge/Firefox
extensions with in-page video detection, Native Messaging host, HLS/DASH
media engine (unprotected streams only), Inno Setup installer script, and a
self-contained Windows publish. Build + 70 automated tests pass on Linux and
in GitHub Actions on windows-latest; visual/tray/extension behavior still
needs a real Windows trial. See [PROJECT_STATUS.md](PROJECT_STATUS.md) for
exactly what is verified where, [USER_GUIDE.md](USER_GUIDE.md) to use it, and
[docs/MEDIA_DETECTION.md](docs/MEDIA_DETECTION.md) for media detection limits.

## Engine highlights (Phase 1)

- URL probing: file size, Range support, ETag, Last-Modified, suggested file
  name (Content-Disposition / final URL after redirects), with a 1-byte Range
  probe fallback when HEAD is rejected or incomplete.
- Segmented downloading via HTTP Range requests (1/2/4/8/16/32/64
  connections, default 8), each segment written at its correct offset in a
  `.part` file, streaming I/O, 64-bit sizes, Arabic/Unicode file names.
- Automatic single-stream fallback when the server does not support Range or
  does not report a content length (including chunked responses).
- Pause/resume/cancel/retry via `CancellationToken`; segment state is
  persisted to SQLite as bytes land on disk, so downloads resume after the
  process restarts. Resume validates size/ETag/Last-Modified and refuses to
  merge bytes when the remote file changed.
- Bounded retries with exponential backoff and `Retry-After` support; clear
  errors for HTTP 403/404/429/5xx.
- The file is renamed from `.part` to its final name only after every range
  is complete and the size checks out; optional SHA-256 verification.
- SQLite persistence (Downloads, DownloadSegments, Categories, Settings,
  plus schema for history/scheduler/browser settings used by later phases).
- A small CLI (`PhantomDM.Cli`) to exercise the engine manually:
  `probe`, `download`, `resume`, `list`. Ctrl+C pauses cleanly.

## Project layout

```text
PhantomDownloadManager/
├── PhantomDM.sln
├── src/
│   ├── PhantomDM.App/             WPF UI (MVVM, ar/en RTL, tray, scheduler)
│   ├── PhantomDM.Domain/          Entities, enums, exceptions
│   ├── PhantomDM.Shared/          File-name sanitizing, categories, hashing
│   ├── PhantomDM.Application/     Contracts, queue, limiter, scheduler, import/export
│   ├── PhantomDM.DownloadEngine/  Segmented download engine
│   ├── PhantomDM.Media/           HLS/DASH engine + media detection helpers
│   ├── PhantomDM.BrowserIntegration/ Native Messaging host (com.phantomdm.host)
│   ├── PhantomDM.Infrastructure/  SQLite repository
│   └── PhantomDM.Cli/             Manual engine test harness
├── tests/PhantomDM.Tests/         xUnit tests with an in-process HTTP simulation
├── browser-extensions/            Chrome/Edge (MV3) + Firefox (MV2) + shared logic
├── installer/                     Inno Setup script + build notes
└── docs/                          Architecture + media detection notes
```

The engine is deliberately UI-independent so the interface can be built (or
replaced) without touching download logic.

## Building and testing

Requires the .NET 10 SDK. See [BUILD.md](BUILD.md).

```bash
dotnet build PhantomDM.sln
dotnet test PhantomDM.sln
```

Tests run entirely against an in-process HTTP simulation
(`SimulatedHttpServer`, an `HttpMessageHandler`) inside the test project;
they need no sockets and no external network access. Real-network behavior
is verified separately when the app is exercised on Windows.

## Trying the engine

```bash
dotnet run --project src/PhantomDM.Cli -- probe https://example.com/file.zip
dotnet run --project src/PhantomDM.Cli -- download https://example.com/file.zip --out ./downloads --connections 8
dotnet run --project src/PhantomDM.Cli -- list
dotnet run --project src/PhantomDM.Cli -- resume <download-id>
```

## Privacy

PhantomDM runs locally. No account, no telemetry, no ads, and download
history is never sent anywhere. Logs record hosts and status codes, never
full URLs with query strings, cookies, or credentials.

## Legal note

Media downloading (later phases) will only support content the site and the
user are permitted to download. PhantomDM does not bypass DRM, paywalls, or
access controls.
