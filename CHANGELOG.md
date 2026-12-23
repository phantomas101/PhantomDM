# Changelog

All notable changes to PhantomDM are documented here.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

<!-- Coordinator: finalize dates/versions when each phase ships. -->

## [Unreleased]

### Added

- Phase 2 — WPF user interface: main window, add-download dialog,
  download details with speed graph, Arabic/English UI with RTL,
  light/dark themes.
- Phase 3 — Queue management UI, speed limiter, search, settings window,
  system tray, scheduler, import/export of download lists and settings.
- Phase 4 — Browser extensions for Chrome/Edge (Manifest V3) and Firefox
  (Manifest V2): media detection, floating download button/panel,
  browser-download capture (ask/always/never, cancelled only after the
  app confirms), context menus, link grabber, per-site capture toggles;
  Native Messaging host (`com.phantomdm.host`) forwarding to the app via
  the `PhantomDM.MediaInbox` named pipe with a
  `%LocalAppData%\PhantomDM\inbox` spool fallback.
- Phase 5 — Media Inspector and lawful HLS/DASH downloading (manifest
  variants, separate audio tracks, subtitles), completion notifications.
  DRM/encrypted streams are detected but refused; no DRM, paywall, or
  access-control bypass.
- Phase 6 — Self-contained Windows publish, Inno Setup installer
  (Program Files, shortcuts, native-host registration for
  Chrome/Edge/Firefox, keep-user-data choice on uninstall), bilingual
  user guide (`USER_GUIDE.md`), media-detection documentation
  (`docs/MEDIA_DETECTION.md`).

## [0.1.0] - 2026-12-22

Phase 1: foundation + download engine (no UI yet).

### Added

- Solution layout: Domain / Shared / Application / DownloadEngine /
  Infrastructure / Cli, with xUnit tests.
- URL probing (HEAD with 1-byte Range fallback): size, Range support,
  ETag, Last-Modified, final URL after redirects, suggested file name.
- Segmented Range downloading (1/2/4/8/16/32/64 connections, default 8)
  into a `.part` file at correct offsets; streaming I/O, 64-bit sizes,
  Arabic/Unicode file names, Windows-safe name sanitizing.
- Single-stream fallback for servers without Range support or known
  content length (including chunked responses).
- Pause/resume/cancel/retry; segment state persisted to SQLite as bytes
  land on disk, so downloads resume after process restart. Resume
  validates size/ETag/Last-Modified and refuses to merge a changed
  remote file.
- Bounded retries with exponential backoff, jitter, and `Retry-After`
  support; typed errors for HTTP 403/404/429/5xx, hash mismatch, and
  changed remote files.
- Final rename only after all ranges complete and size matches;
  optional SHA-256 verification keeps the `.part` file on mismatch.
- Throttled progress events with smoothed speed and ETA; structured
  logging that records host/status only (never full URLs or credentials).
- SQLite persistence (WAL): Downloads, DownloadSegments, Categories
  (7 built-ins seeded), Settings, plus schema reserved for history,
  scheduler, and browser settings.
- CLI harness: `probe`, `download`, `resume`, `list`.
- README, BUILD, architecture notes, and project status documentation.

### Notes

- Built and tested on Linux; engine tests use an in-process HTTP
  simulation (22/22 passing). Windows verification comes with later
  phases.
