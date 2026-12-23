# PhantomDM.App — WPF UI (Phases 2+3)

Windows-only WPF front end (`net10.0-windows`, `UseWPF` + `UseWindowsForms`
for the tray icon, `EnableWindowsTargeting` so it cross-builds on Linux).
No external NuGet packages: hand-rolled MVVM + composition root
(`Services/AppServices.cs`). Coordinator: add this project to the solution;
nothing else needs wiring. Assembly name is `PhantomDM` (PhantomDM.exe).

## How downloads run

`DownloadQueueService` pre-creates the `DownloadRecord` (status Queued, no
segments, user-chosen category/folder/name) and runs it via
`SegmentedDownloadEngine.ResumeAsync(id)` — the engine plans segments when
none exist, and this preserves the user's category (the engine's
`DownloadAsync` would auto-classify). Pause = cancel the per-download
`CancellationTokenSource` (engine persists Paused state first). Stop =
cancel + mark Canceled. Restart = delete `.part` + `SaveStateAsync(record, [])`.
Max simultaneous (default 3), priority ordering, move up/down/top/bottom,
start-now (bypasses the limit), pause/resume/stop all, auto-start next.

## Speed limiter

The engine accepts an injected `HttpClient`, so each download gets its own
client: `ThrottlingHandler` (token bucket over the response stream) wrapping
`SocketsHttpHandler` (proxy from settings; TLS verification always on).
One shared global bucket = true aggregate cap; optional per-download bucket
(`DownloadRecord.SpeedLimitBytesPerSecond`). Presets 100 KB/s–10 MB/s +
custom + unlimited, changeable live from menu/toolbar/tray/settings.

## Settings & scheduler storage

All settings (language, theme, folders, proxy, notifications, window/column
layout, category folders, scheduler tasks) persist as JSON in the SQLite
`Settings` table under key `app.settings.v1` — the repository exposes no
category-update or scheduler API, and the reserved `SchedulerTasks` table
lacks the needed shape, so Infrastructure was left untouched. The proxy
password is DPAPI-protected (CurrentUser) before storage, never plain text.
DB: `%LocalAppData%\PhantomDM\phantomdm.db`; logs in `...\PhantomDM\logs`.

Scheduler: checks every 30 s; inside an enabled task window the queue runs
with that task's max-concurrent/speed overrides; at window end the queue is
held and running downloads pause. After-completion actions: notify, sound,
exit, sleep, hibernate, shutdown (explicit 60 s cancellable countdown).

## Media inbox pipe protocol (for the native-messaging host)

Named pipe **`PhantomDM.MediaInbox`**, newline-delimited UTF-8 JSON, one
message per line (max 4 MB/line). The native host connects as a client and
forwards extension messages verbatim; multiple sequential connections are
accepted. Malformed lines are logged and skipped.

Media detection (feeds the Media Inspector, grouped by page):

```json
{"type":"media-detected","pageUrl":"https://example.com/watch","pageTitle":"Example",
 "items":[{"url":"https://cdn.example.com/v.mp4","kind":"video",
   "contentType":"video/mp4","size":12345678,"width":1280,"height":720,
   "bitrate":2500000,"thumbnailUrl":"https://…/t.jpg",
   "referer":"https://example.com/watch","userAgent":"Mozilla/5.0 …",
   "groupId":"tab-42","filename":"video.mp4"}]}
```

`kind` is `video` / `audio` / `stream` (HLS/DASH manifests are listed; the
engine downloads them as plain files — manifest parsing is a later phase).
All item fields except `url` are optional; unknown size/quality stay blank
in the UI, never guessed. Separate audio/video items download separately.
`referer`/`userAgent` are injected as request headers for that download
(session-only, not persisted).

Direct download request (enqueues immediately, starts now):

```json
{"type":"download-request","url":"https://example.com/file.zip",
 "pageUrl":"https://example.com/","referer":"https://example.com/",
 "userAgent":"Mozilla/5.0 …","filename":"file.zip"}
```

## Localization & themes

`Resources/Strings.en.xaml` / `Strings.ar.xaml` (234 keys each, parity
generated), runtime switch with RTL/LTR `FlowDirection`; numbers/URLs are
forced LTR. `Resources/Themes/Light.xaml` / `Dark.xaml` (deep navy/teal),
runtime switch, both persisted.

## Known gaps / not runtime-verified

Built on Linux only — WPF/tray/registry/power actions need verification on
Windows. Single-instance second launch shows a message instead of focusing
the first window. HLS/DASH manifest downloading not implemented (listed in
inspector only). Referer/User-Agent not persisted across restarts.
