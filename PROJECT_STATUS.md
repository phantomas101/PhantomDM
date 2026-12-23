# PhantomDM — Project Status

Last updated: 2026-12-23 (Phases 1-6 implemented; Windows trial pending)

## Summary

All planned phases are implemented and pushed to
github.com/phantomas101/PhantomDM. Local verification (Linux, .NET SDK
10.0.405): full solution Release build **0 warnings / 0 errors**; test suite
**70/70 passed** (22 engine + 48 media/native-host/queue/limiter/scheduler/
import-export). GitHub Actions on windows-latest built+tested green at Phase 1
(run #2, after fixing a pause/resume test timing race the Windows runner
exposed); later pushes trigger the same workflow including self-contained
win-x64 publish of the WPF app as an artifact — check the Actions tab for the
latest run result. **Nothing visual has been run on Windows yet**: WPF
rendering/RTL layout, tray, registry start-with-Windows, DPAPI, named pipe,
browser extensions in a real browser, installer compilation, and real-network
downloads all await Ahmed Ali's Windows 10 trial. That trial is the remaining
verification step, not more code.

## Completed

- **Phase 1 — Engine**: segmented Range downloading (1-64 connections),
  `.part` offsets, single-stream fallback, pause/resume persisted in SQLite
  across restarts, changed-file refusal, bounded retry + Retry-After,
  SHA-256, categories, CLI harness.
- **Phase 2 — WPF UI**: main window (menu/toolbar/sidebar/virtualized grid/
  status bar), add-download dialog (clipboard detect, probe, duplicate +
  conflict handling, drag-drop, bulk), details window (60s speed graph,
  segmented bar), Arabic/English runtime switch with RTL/LTR, light/dark
  themes, persisted window/column layout, error log file, friendly errors.
- **Phase 3 — Queue/limiter/settings/tray/scheduler/search/import-export**:
  queue with max-simultaneous/priorities/move/start-now/pause-resume-stop-all;
  token-bucket limiter (global shared + per-download, presets + custom,
  genuinely throttles the engine's HttpClient); settings window (6 tabs,
  proxy with TLS verification always on, DPAPI proxy password,
  export/import/reset); system tray with menu/tooltip/balloons; scheduler
  (weekdays, overnight windows, concurrency/speed overrides, after-completion
  actions with cancellable shutdown countdown); instant search; full context
  menus (delete record/file/both distinguished); TXT/JSON import, JSON/CSV
  export; hash verification SHA-256/SHA-1/MD5. Tested pure logic for
  queue/limiter/scheduler/import-export lives in PhantomDM.Application.
- **Phase 4 — Browser integration**: Chrome/Edge MV3 + Firefox MV2 extensions
  (webRequest media detection incl. dynamic/iframe requests, per-tab
  deduped/grouped registry with segment suppression, floating button/panel in
  shadow DOM showing confirmed facts only, download capture cancelled only
  after host confirmation, context menus, link grabber, per-site toggles,
  popup/options); Native Messaging host `com.phantomdm.host`
  (length-prefixed JSON, URL validation, Cookie/Authorization stripped,
  named-pipe forward to `PhantomDM.MediaInbox`, spool fallback imported on
  app start); registration scripts + manifest templates.
- **Phase 5 — Media**: HLS master/media playlists (variants, audio/subtitle
  renditions, EXT-X-MAP/BYTERANGE, live polling), DASH MPD
  (SegmentTemplate/Timeline/List/Base, BaseURL), relative URLs, segment
  retry/resume/order verification, separate tracks, FFmpeg mux when present
  (separate tracks + explicit status otherwise), Media Inspector window fed
  by the extension, manifest downloads wired from inspector and extension
  requests. Encrypted HLS / DRM DASH refused before any segment fetch. No
  DRM/paywall/access-control bypass anywhere.
- **Phase 6 — Production**: Inno Setup script (shortcuts, run-after-install,
  native-host registry for Chrome/Edge/Firefox, keep-data uninstall, upgrade
  preserves settings); update service configurable and **inactive until a
  real HTTPS feed URL is set** (SHA-256 verified, user-approved install, no
  fake URLs); USER_GUIDE (Arabic+English), CHANGELOG, MEDIA_DETECTION docs;
  self-contained win-x64 publish of app + native host verified locally
  (PhantomDM.exe produced; publish folder ~176 MB before zip).

## Tested

- Local: build 0/0; **70/70 tests** — engine (simulated HTTP: Range, pause/
  resume fresh engine, changed file, 503 retry, Arabic names, chunked),
  media (HLS/DASH parsing, variant selection, retry, resume-skips-done,
  corrupted-segment refetch, encrypted/DRM refusal with zero segment
  requests, live polling, grouping), native messaging (framing round-trip,
  truncated/oversize, credential stripping, spool), queue (cap/priority/
  move/start-now), limiter (elapsed-measured throughput), scheduler
  (overnight windows), import/export/hash vectors. Extension detection logic
  unit-checked under Node 11/11; all extension JS passes `node --check`;
  manifests valid JSON.
- CI: windows-latest build+test green at Phase 1; workflow also publishes
  the WPF app self-contained win-x64 as an artifact. Verify the latest run
  on the Actions tab (coordinator could not view it directly).
- Native host exercised over real stdin/stdout framing (ping, spool with
  cookie stripped, malformed input, clean exit).

## Known limitations (honest)

- **Windows runtime unverified**: UI rendering/RTL, tray, registry, DPAPI,
  power actions, named pipe between host and app, extensions in real
  Chrome/Edge/Firefox, installer compile (no `iscc` in Linux env), real
  ffmpeg mux, real-network/real-site media detection. No site/player is
  claimed supported until tested; see docs/MEDIA_DETECTION.md matrix.
- Extension PNG icons and the app .ico are binary and could not be pushed
  through the GitHub connector (UTF-8 only); they are in the source zip and
  deliverable zip, not yet on GitHub.
- Chrome/Edge native-host `allowed_origins` uses placeholder extension IDs
  until store publication (options page shows the real ID; installer README
  explains the fix).
- Live HLS sliding-window segment shifts restart track state rather than
  merging wrong segments; DASH dynamic is a snapshot; multi-period DASH
  downloads the first period (warned). Second app launch shows "already
  running" instead of focusing the first window. Referer/User-Agent from the
  extension are session-only.
- Engine tests use in-process HTTP simulation (sandbox blocks TCP);
  real-socket behavior is part of the Windows trial.
- Resume against no-Range servers restarts from zero (by necessity, warned).

## Build / run / publish

```bash
dotnet build PhantomDM.sln -c Release
dotnet test PhantomDM.sln -c Release
dotnet publish src/PhantomDM.App -c Release -r win-x64 --self-contained true -o publish
dotnet publish src/PhantomDM.BrowserIntegration -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish-host
```

## Next step

Ahmed Ali's Windows trial: unzip PhantomDM-win-x64.zip, double-click
PhantomDM.exe, try a real download + pause/resume, switch Arabic/dark, load
the Chrome extension unpacked, run install-native-host, test media detection
on a page with unprotected video; send screenshots + the log file from
%LocalAppData%\PhantomDM\logs for anything that misbehaves.
