# PhantomDM browser extensions

Chrome/Edge (Manifest V3) and Firefox (Manifest V2) extensions that send
downloads and detected media to the PhantomDM desktop app over Native
Messaging. The desktop app and its native host (`PhantomDM.NativeHost.exe`,
host name `com.phantomdm.host`) must be installed first — the installer
registers the host with each browser (see `../installer/README.md`).

> Status: implemented but **not yet live-tested in a real browser** against
> real sites/players. JavaScript syntax and JSON manifests are validated;
> behaviour on specific sites is unverified until the Windows trial.

## Layout

```text
browser-extensions/
├── shared/    Canonical copies of the JS/HTML/CSS/icons (edit these)
├── Chrome/    Loadable Chrome/Edge extension (manifest.json + copies)
├── Firefox/   Loadable Firefox extension (manifest.json + copies)
└── Edge/      Empty on purpose: Edge loads the Chrome/ folder as-is
```

There is no bundler. An unpacked extension cannot reference files outside
its own root folder, so `shared/` files are duplicated into `Chrome/` and
`Firefox/`. **Keeping copies in sync:** after editing anything in `shared/`,
copy it over both browser folders, e.g. from this directory:

```bash
for d in Chrome Firefox; do cp shared/*.js shared/*.html shared/*.css "$d"/; cp shared/icons/*.png "$d"/icons/; done
```

The same background/content/popup/options code runs in both browsers: it
picks `browser.*` (Firefox, promise-based) or `chrome.*` (MV3,
promise-based) at runtime. Only the manifests differ.

### Why Firefox is MV2

Firefox supports MV3, but its MV3 implementation historically restricts
`webRequest` and host-permission behaviour differently from Chrome, while
MV2 in Firefox still allows a persistent background page and full
observation-style `webRequest`. Observation is all we need (we never block
or modify requests), and MV2 keeps the media registry alive without
service-worker lifetime workarounds. The code is written so an MV3
Firefox manifest would need only manifest changes plus the same
service-worker caveats as Chrome. `browser_specific_settings.gecko.id`
is `phantomdm@phantomas101`; the native-host manifest for Firefox must
list that ID under `allowed_extensions`.

## Install (developer / unpacked)

First install PhantomDM itself so the native host is registered. Then:

### Chrome

1. Open `chrome://extensions`, enable **Developer mode**.
2. **Load unpacked** → select the `Chrome/` folder.
3. Open the extension's **Options** page and note the **Extension ID**.
   The native-host manifest's `allowed_origins` must contain
   `chrome-extension://<that-id>/`. The installer writes a placeholder;
   for an unpacked install the ID depends on the folder path, so update
   `%ProgramFiles%\PhantomDM\native-host\com.phantomdm.host.chrome.json`
   (see installer README) and restart Chrome.
4. The popup should show **“PhantomDM connected”**.

### Edge

Same as Chrome via `edge://extensions` → **Load unpacked** → `Chrome/`
folder. Edge uses its own registry key and its own extension ID; update
`com.phantomdm.host.edge.json` the same way.

### Firefox

1. Open `about:debugging#/runtime/this-firefox`.
2. **Load Temporary Add-on…** → select `Firefox/manifest.json`.
   (Temporary add-ons are removed when Firefox closes. A permanent
   install needs a signed `.xpi` from addons.mozilla.org, or Firefox
   Developer Edition/Nightly with signing disabled.)
3. No ID editing needed: the Firefox host manifest allows the fixed
   gecko ID `phantomdm@phantomas101`.

### Store distribution (later)

Chrome Web Store / Edge Add-ons / AMO listings would give stable
extension IDs, letting the installer write final `allowed_origins` with
no manual step. Until then the placeholder + options-page ID flow above
is the honest state. Store review will ask about `<all_urls>`; the
justification below is written for that.

## What it does

- **Media detection** — observes response headers (`webRequest`) for
  video/audio files and HLS (`.m3u8`) / DASH (`.mpd`) manifests, by
  content type and extension. Stream segments (`.ts`, `.m4s`, chunk-style
  names) are not listed individually; the manifest is the item. Detected
  items are kept per tab, deduplicated, and grouped by page.
- **Floating button + panel** — appears on the page (shadow DOM, so page
  CSS/players are untouched) when media is detected; lists items with
  name, thumbnail (page `og:image`/poster if present), and size/quality
  **only when actually known** (Content-Length, or a quality stated in
  the file/manifest name). Each item has a Download button.
- **Download capture** — when you start a browser download of a
  capturable file, the extension can ask / always / never hand it to
  PhantomDM (options page). The browser download is paused while asking,
  and cancelled **only after** PhantomDM confirms `{ok:true}`. If the app
  is unreachable, the browser download resumes untouched.
- **Context menus** — Download with PhantomDM (link/media/page),
  Download all links, Download selected links, Download images/videos
  on page (direct files the page exposes), Open Media Inspector,
  per-site capture toggle.
- **Popup** — detected media for the tab, per-site capture toggle, host
  connection status, link grabber with type filters.
- **Options** — capture mode, minimum size, site allow/block lists.

Messages to the host are JSON: `ping`, `download-request`,
`media-detected`, `link-grabber` (contract in `../docs/MEDIA_DETECTION.md`).

## Permissions, honestly

| Permission | Why |
| --- | --- |
| `downloads` | Notice browser downloads, pause/resume/cancel them when handing over to PhantomDM. |
| `contextMenus` | The right-click menu entries. |
| `nativeMessaging` | Talk to the local PhantomDM app. This is the only channel data leaves through, and it goes to your own PC. |
| `webRequest` + host `<all_urls>` | Media can be served from any CDN domain, so detection must observe headers on all sites. Observation only: no blocking, no modification, **no response-body access** (MV3 cannot read bodies anyway). Without `<all_urls>` detection would only work on pre-listed sites, which defeats the feature. |
| `tabs` | Know which tab media belongs to, its URL/title for grouping and the popup. (`activeTab` alone is not enough: detection happens on background tabs and before any user gesture.) |
| `storage` | Your settings (capture mode, site lists/toggles). Local only. |
| `scripting` (Chrome) | Declared for future on-demand injection; the content script is currently declared statically in the manifest. |
| `notifications` | Ask-before-capture prompt (Chrome/Edge) and failure notices. |

## Privacy

- No analytics, no telemetry, no accounts, no external requests of any
  kind. The extension makes **zero** network requests itself.
- No browsing-history collection. Detected-media lists live in memory per
  tab and are discarded when the tab closes or navigates.
- Only headers needed for detection are read: `Content-Type`,
  `Content-Length`, plus the request's `Referer` and `User-Agent` (sent
  to the local app so it can fetch the file the same way the browser
  did). Cookies and `Authorization` headers are never read or stored.
- Data goes only to the local PhantomDM app, only for items you act on
  (or downloads you started, per your capture setting).

## Per-browser limits (read before filing bugs)

- **Chrome/Edge MV3:** the background is a service worker that Chrome may
  stop when idle; the per-tab media registry is in memory, so after a
  worker restart the list rebuilds from new requests (reload/play again).
  `webRequest` is observation-only in MV3 and cannot read response
  bodies, so qualities inside an HLS/DASH manifest are resolved by the
  desktop app after you send the manifest, not by the extension.
- **Cross-origin iframes:** network detection sees media requests from
  subframes, but the content script runs in the top frame only, so the
  floating panel reflects the top page; media inside a cross-origin
  iframe still appears (from its network requests) but its DOM
  (poster/title) cannot be read.
- **Firefox:** ask-before-capture uses an in-page confirm dialog because
  Firefox notifications lack reliable action buttons. If no page can be
  asked, the browser download proceeds.
- **DRM / encrypted streams** (Widevine/FairPlay/PlayReady, encrypted
  HLS/DASH): a manifest may be *detected*, but PhantomDM refuses to
  download protected content. No DRM, paywall, or access-control bypass
  exists or is planned.
- **Sites/players not live-tested yet:** effectively all of them —
  YouTube, Vimeo, Twitch, Facebook, X/Twitter, news-site players, and
  generic HTML5 players have **not** been verified end-to-end. Expect
  per-site quirks (signed URLs expiring, separate audio/video tracks,
  blob:/MSE players whose real URLs only appear as segment requests).
- Blob URLs and MediaSource Extensions: the underlying manifest/segment
  requests are what get detected; `blob:` URLs themselves are not
  downloadable and are never offered.
