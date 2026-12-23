# Media detection & Media Inspector

How PhantomDM notices downloadable media in the browser, how it reaches
the desktop app, and — just as important — what it refuses or cannot do.

> Status: extension side implemented, **not yet live-tested** against real
> sites/players. The desktop-side contract below is what the native host
> and app are built against. Anything marked "simulated" was verified
> only by unit-style checks of the detection logic, not in a browser.

## Architecture

```text
Browser tab (page / player / iframes)
   │  network requests
   ▼
Extension background (Chrome/Edge MV3 service worker · Firefox MV2 page)
   │  webRequest header observation → per-tab media registry
   ├── floating button/panel (content script, shadow DOM)
   ├── popup / context menus
   │  Native Messaging (JSON, one-shot per message)
   ▼
PhantomDM.NativeHost.exe  (host name: com.phantomdm.host)
   │  forwards via named pipe "PhantomDM.MediaInbox"
   │  (fallback: spool files in %LocalAppData%\PhantomDM\inbox)
   ▼
PhantomDM app — Media Inspector / download queue
```

The extension never downloads media itself and never makes network
requests. It detects and forwards; the app probes, resolves manifests,
and downloads with the normal engine.

### Message contract (extension → host)

```jsonc
{ "type": "ping" }
{ "type": "download-request", "url": "...", "pageUrl": "...",
  "pageTitle": "...", "referer": "...", "userAgent": "...",
  "filename": "..." }
{ "type": "media-detected", "pageUrl": "...", "pageTitle": "...",
  "items": [ { "url": "...", "kind": "video|audio|hls|dash|subtitle",
               "contentType": "...", "size": 12345, "width": 1920,
               "height": 1080, "bitrate": null, "thumbnailUrl": "",
               "referer": "...", "userAgent": "...", "groupId": "..." } ] }
{ "type": "link-grabber", "pageUrl": "...", "pageTitle": "...",
  "links": [ { "url": "...", "text": "..." } ] }
```

Host replies `{ "ok": true }`, `{ "ok": true, "queued": true }`, or
`{ "ok": false, "error": "..." }`. Unknown numeric facts are `null`,
never invented: `size` only from `Content-Length`, `width`/`height` only
when a file/manifest name states them (labelled "from file name" in the
UI), `bitrate` only if a future manifest parse in the app provides it.

## Detection signals

Observation only (`webRequest.onHeadersReceived` + `onBeforeRequest`),
headers only — no response bodies (MV3 cannot read them anyway).

| Signal | Kind |
| --- | --- |
| `Content-Type: application/vnd.apple.mpegurl`, `application/x-mpegurl`, or URL path ends `.m3u8` | `hls` |
| `Content-Type: application/dash+xml`, or path ends `.mpd` | `dash` |
| `Content-Type: video/*`, or path ends `.mp4/.webm/.m4v/.mov/.mkv/.avi/.ogv/.3gp` | `video` |
| `Content-Type: audio/*`, or path ends `.mp3/.m4a/.aac/.ogg/.wav/.flac/.opus` | `audio` |
| `Content-Type: text/vtt` / `application/x-subrip`, or `.vtt/.srt` | `subtitle` |

Generic content types (`application/octet-stream`, `text/plain`, missing)
fall back to the URL extension, which is how many CDNs serve manifests
and MP4s. `Content-Length` is captured as the item size when present.
From request headers only `Referer` and `User-Agent` are kept (so the
app can fetch the file the way the browser did); cookies and
`Authorization` are never read.

Because detection watches the network layer, it also sees:

- **Dynamically loaded media** (JS-injected players, lazy-loaded sources)
  — whenever the request happens, not just at page load.
- **Iframe/subframe requests** — media fetched by an embedded player is
  registered to the tab even though the content script runs only in the
  top frame.

## Grouping and deduplication rules

- Registry is **per tab**; navigating the tab clears it, closing the tab
  discards it. Nothing is persisted.
- Items are deduplicated by full URL (fragment ignored) + kind. Query
  strings are kept: signed CDN URLs that differ by query are treated as
  different items rather than merged unsafely. Repeat requests update
  size/content-type/referer on the existing item.
- All items from one tab+page share a `groupId`
  (`tab<id>:<page-host>`) so the app can present related items together —
  e.g. a video file, a separate audio track, and subtitle files.
- **Segments are not items.** `.ts`, `.m4s`, `.cmfv/.cmfa/.cmft`, `.m4i`
  URLs are always ignored, as are chunk-style names
  (`seg-00123.mp4`, `chunk_45.m4v`, …) and, once a manifest is known for
  the tab, numbered pieces (`..._000123.mp4`). The `.m3u8`/`.mpd`
  manifest is the single registered item for a stream.

## Floating button, panel, popup

- When a tab has ≥1 detected item, the content script shows a floating
  **“⬇ PhantomDM · N”** button (bottom corner, shadow DOM with a closed
  root and `pointer-events` only on its own controls, so page CSS and
  the player are untouched). It can be dismissed per site ("Hide on this
  site", remembered in extension storage).
- The panel lists items: file name, kind, size/quality **only if known**,
  thumbnail from the page's `og:image` or a `<video poster>` when the
  page provides one. Each item's **Download** button sends a
  `download-request` via the background script to the host.
- The toolbar popup shows the same list for the current tab, the
  per-site capture toggle, host connection status (`ping`), and the
  link grabber (collect page links, filter by type, send selected).
- Context menus: Download with PhantomDM (link/media/page), Download all
  links, Download selected links, Download images/videos on page
  (direct files the page exposes via `<img>/<video>/<audio>` plus
  detected network media), Open Media Inspector, per-site capture toggle.

## Browser-download capture

When the user starts a browser download of a capturable file type, the
extension (per options: ask / always / never, minimum size, site
allow/block lists, per-site toggle) pauses the browser download and
offers it to PhantomDM. **The browser download is cancelled only after
the host replies `{ok:true}`.** Host missing, slow (6 s timeout), or
refusing ⇒ the browser download resumes untouched and a notification
explains. Files that finish before the pause lands are left alone
rather than duplicated. Ask-mode uses notification buttons on
Chrome/Edge and an in-page confirm on Firefox (its notifications lack
reliable buttons); no answer within 30 s ⇒ browser keeps the download.

## Media Inspector flow

"Open Media Inspector" (panel, popup, or context menu) sends one
`media-detected` message with the tab's current items. The native host
forwards it to the app over the `PhantomDM.MediaInbox` named pipe, or
spools it to `%LocalAppData%\PhantomDM\inbox` if the app is not running,
so items are not lost. The app then shows the items grouped by page,
probes/resolves manifests itself (variant playlists, separate audio
tracks, subtitles), and lets the user pick what to queue. Quality/size
shown in the app come from that probing — the extension's numbers are
only the header/name facts described above.

## HLS / DASH handling and refusals

- The extension forwards the **manifest URL**; variant/segment handling
  is the app's job.
- **DRM and encryption are refused.** Widevine/FairPlay/PlayReady
  protected streams and encrypted HLS/DASH (e.g. `EXT-X-KEY` with
  non-identity methods, DASH `ContentProtection`) may be *detected* as a
  manifest, but PhantomDM will not download or decrypt them. There is no
  DRM, paywall, login-wall, or access-control bypass, and none is
  planned. Only content the site and user are permitted to download is
  supported.
- Signed/expiring URLs are forwarded as-is with referer/UA; if the
  signature has expired by download time the server will refuse, and the
  app surfaces that error rather than retrying around it.

## Per-browser limits

| Limit | Chrome/Edge (MV3) | Firefox (MV2) |
| --- | --- | --- |
| Background lifetime | Service worker may be stopped when idle; in-memory registry rebuilds from new requests | Persistent background page; registry survives |
| `webRequest` | Observation only; no body access | Observation used; blocking available but deliberately unused |
| Ask-before-capture UI | Notification with buttons | In-page confirm dialog |
| Cross-origin iframe DOM | Not readable (network requests still detected) | Same |
| Content script | Top frame only | Top frame only |
| Install | Unpacked (dev mode) or store | Temporary add-on, or signed XPI via AMO |

## Testing matrix

Honest status as of writing. "Simulated" = detection-logic checks run
under Node against crafted URLs/headers; no real browser, site, or
player has been exercised yet.

| Scenario | Status |
| --- | --- |
| Direct MP4/WebM file (content-type + extension) | Simulated |
| HLS manifest (`.m3u8`, incl. generic content type) | Simulated |
| DASH manifest (`.mpd`, `application/dash+xml`) | Simulated |
| Segment suppression (`.ts`/`.m4s`/chunk names) | Simulated |
| Quality hint only from name, never invented | Simulated |
| Multi-video page (several items, grouping) | Not live-tested |
| HTML5 `<video>` player, dynamic/JS-loaded source | Not live-tested |
| Iframe-embedded player (incl. cross-origin) | Not live-tested |
| Separate audio + video tracks, subtitles | Not live-tested |
| Browser-download capture ask/always/never, host absent | Not live-tested |
| Floating panel vs. real players (layout, z-index) | Not live-tested |
| YouTube / Vimeo / Twitch / Facebook / X players | Not live-tested |
| DRM stream detected → refused by app | Not live-tested |
| Native host pipe + inbox spool round-trip | Not live-tested |
