# PhantomDM architecture (Phase 1)

## Layers

- **PhantomDM.Domain** — entities (`DownloadRecord`, `DownloadSegment`,
  `Category`), status enums, probe result, and typed exceptions. No
  dependencies.
- **PhantomDM.Shared** — pure helpers: Windows-safe file-name sanitizing
  (Unicode/Arabic preserved), extension-to-category classification, SHA-256,
  byte-size formatting. No dependencies.
- **PhantomDM.Application** — contracts only: `IDownloadEngine`,
  `IDownloadRepository`, `DownloadRequest`, `DownloadProgress`,
  `DownloadEngineOptions`. Depends on Domain + Shared.
- **PhantomDM.DownloadEngine** — `SegmentedDownloadEngine`, the only place
  that talks HTTP and writes `.part` files. Depends on Application, Domain,
  Shared, and `Microsoft.Extensions.Logging.Abstractions`.
- **PhantomDM.Infrastructure** — `SqliteDownloadRepository` (raw ADO.NET over
  `Microsoft.Data.Sqlite`, no ORM). Depends on Application + Domain.
- **PhantomDM.Cli** — Phase 1 manual harness composing engine + repository.
  The Phase 2 WPF app will compose the same pieces behind MVVM view models;
  no download logic lives in the CLI.

## Download flow

1. **Probe** — HEAD first; if it fails, lacks a length, or does not advertise
   `Accept-Ranges: bytes`, a `GET Range: bytes=0-0` probe decides Range
   support, total size (from `Content-Range`), ETag/Last-Modified, final URL
   after redirects, and the suggested file name.
2. **Plan** — with Range support and a known size, the file is split into up
   to N segments (default 8; minimum segment size avoids silly splits of
   small files). Otherwise a single segment streams the whole body.
3. **Transfer** — each segment issues `Range` requests (with `If-Range`
   validators when available), streams through a pooled buffer, writes at its
   offset in the pre-sized `.part` file, flushes, and only then advances and
   periodically persists its `DownloadedBytes`. Persisted state therefore
   never claims bytes that are not on disk.
4. **Retry** — retryable failures (408/429/5xx, network, premature close)
   retry per segment from the current offset with exponential backoff +
   jitter, honoring `Retry-After`, bounded by `MaxRetries` consecutive
   failures. A segment that makes progress resets its failure count.
5. **Pause** — cancelling the token stops workers, marks the download
   `Paused`, and persists record + segments in one transaction before the
   `OperationCanceledException` propagates.
6. **Resume** — re-probes and validates size/ETag/Last-Modified against the
   stored record; a changed remote file raises `RemoteFileChangedException`
   instead of merging incompatible bytes. Missing/truncated `.part` files
   clamp claimed progress to what is actually on disk.
7. **Finalize** — all ranges complete + size match (+ optional SHA-256) are
   verified before `.part` is renamed to the final name. Any failure keeps
   the `.part` file and records the error.

## Persistence

SQLite in WAL mode. Tables: `Downloads`, `DownloadSegments` (unique per
download+index, cascade delete), `Categories` (seeded with the seven
built-in categories), `Settings` (including `schema_version`), plus
`DownloadHistory`, `SchedulerTasks`, and `BrowserSettings` schema reserved
for later phases. Schema creation is idempotent. Writes are serialized
through a semaphore because segment workers persist concurrently. No
passwords, cookies, or session data are stored.

## Threading and resources

Segment workers are async tasks over one shared `HttpClient`
(`SocketsHttpHandler`, max 64 connections/server, no automatic
decompression). Buffers come from `ArrayPool`. Progress events are throttled
(default 250 ms) with a smoothed speed estimate, so a future UI never
repaints per byte.


## UI, queue, limiter, scheduler (Phases 2-3)

`PhantomDM.App` is a hand-rolled MVVM WPF app (no external MVVM/DI packages).
`DownloadQueueService` pre-creates queued records and runs them through
`engine.ResumeAsync(id)` so user category/folder survive; max-simultaneous,
priorities, move/start-now, pause=cancel-token. Speed limiting is a token
bucket in a `DelegatingHandler` wrapping the engine's injected `HttpClient`:
one shared global bucket (aggregate cap) plus per-download buckets; proxy
from settings, TLS verification never disabled. Scheduler tasks, settings,
window/column layout persist as JSON in the SQLite Settings table; proxy
password is DPAPI-protected. Tray via WinForms `NotifyIcon` interop.
Application-layer logic (queue manager, token bucket, scheduler evaluation,
import/export, hashing) also exists as tested pure logic in
`PhantomDM.Application/{Queue,Limiting,Scheduling,ImportExport}`.

## Browser integration + media (Phases 4-5)

Extensions (Chrome/Edge MV3, Firefox MV2) observe media via `webRequest`
headers, keep a per-tab deduped/grouped registry (HLS/DASH segments are
suppressed, never listed individually), show a shadow-DOM floating
button/panel with confirmed facts only, and capture browser downloads only
after the native host confirms. `PhantomDM.NativeHost` speaks length-prefixed
JSON, validates http/https, strips Cookie/Authorization, forwards
newline-JSON to the app's `PhantomDM.MediaInbox` named pipe, and spools to
`%LocalAppData%\PhantomDM\inbox` when the app is closed (imported on next
start). The Media Inspector lists detected media grouped by page; HLS/DASH
items download through `PhantomDM.Media`: master/media playlist and MPD
parsing, variant/representation selection, relative URLs, segment
retry/resume (sidecar state)/order verification, separate audio/subtitle
tracks, FFmpeg stream-copy mux when present (separate tracks + explicit
status otherwise). Encrypted HLS and DRM DASH are refused before any segment
fetch. See `docs/MEDIA_DETECTION.md` for limits and the testing matrix.

## Updates (Phase 6)

`UpdateService` is inactive until the user sets an HTTPS update-feed URL in
settings (no update server ships, no fake URLs). It compares versions,
downloads the package, verifies SHA-256 from the feed, and launches the
installer only after explicit user approval.
