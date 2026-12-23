/*
 * PhantomDM — shared media/link detection logic.
 *
 * This file is the canonical copy. Because the extensions are loaded
 * unpacked with no bundler/build step, an identical copy lives in
 * ../Chrome/detection.js and ../Firefox/detection.js (an extension cannot
 * reference files outside its own root folder). If you edit this file,
 * copy it over both duplicates — see ../README.md ("Keeping copies in sync").
 *
 * Pure functions only: no browser APIs, no network, no storage.
 * Nothing here invents quality/size data; hints are only parsed from a
 * file/manifest name that already contains them, and are labelled as such.
 */
'use strict';

(function (global) {
  // Extension -> media kind. Only direct, lawful file/stream formats.
  var EXT_KIND = {
    mp4: 'video', webm: 'video', m4v: 'video', mov: 'video',
    mkv: 'video', avi: 'video', ogv: 'video', '3gp': 'video',
    mp3: 'audio', m4a: 'audio', aac: 'audio', ogg: 'audio',
    oga: 'audio', wav: 'audio', flac: 'audio', opus: 'audio',
    m3u8: 'hls', mpd: 'dash',
    vtt: 'subtitle', srt: 'subtitle'
  };

  // Content-Type (without parameters) -> media kind.
  var TYPE_KIND = {
    'application/vnd.apple.mpegurl': 'hls',
    'application/x-mpegurl': 'hls',
    'audio/mpegurl': 'hls',
    'application/dash+xml': 'dash',
    'video/mp4': 'video', 'video/webm': 'video', 'video/quicktime': 'video',
    'video/x-m4v': 'video', 'video/x-matroska': 'video',
    'video/x-msvideo': 'video', 'video/ogg': 'video',
    'audio/mpeg': 'audio', 'audio/mp4': 'audio', 'audio/aac': 'audio',
    'audio/ogg': 'audio', 'audio/wav': 'audio', 'audio/x-wav': 'audio',
    'audio/flac': 'audio', 'audio/opus': 'audio',
    'text/vtt': 'subtitle', 'application/x-subrip': 'subtitle'
  };

  // Stream segment extensions. These are pieces of an HLS/DASH stream, not
  // standalone downloads; the manifest (.m3u8/.mpd) is what gets registered.
  var SEGMENT_EXTS = { ts: 1, m4s: 1, cmfv: 1, cmfa: 1, cmft: 1, m4i: 1 };

  // File types the browser-download capture will consider handing to
  // PhantomDM. Deliberately excludes web pages and tiny assets.
  var CAPTURABLE_EXTS = {};
  [
    'zip', 'rar', '7z', 'tar', 'gz', 'bz2', 'xz', 'iso', 'img',
    'exe', 'msi', 'dmg', 'pkg', 'deb', 'rpm', 'apk',
    'mp4', 'webm', 'm4v', 'mov', 'mkv', 'avi', 'mp3', 'm4a', 'aac',
    'ogg', 'wav', 'flac', 'opus',
    'pdf', 'epub', 'mobi', 'doc', 'docx', 'xls', 'xlsx', 'ppt', 'pptx',
    'bin', 'dat'
  ].forEach(function (e) { CAPTURABLE_EXTS[e] = 1; });

  // Link-grabber filter groups shown as checkboxes in the popup.
  var LINK_GROUPS = {
    video: ['mp4', 'webm', 'm4v', 'mov', 'mkv', 'avi', 'ogv'],
    audio: ['mp3', 'm4a', 'aac', 'ogg', 'wav', 'flac', 'opus'],
    archive: ['zip', 'rar', '7z', 'tar', 'gz', 'bz2', 'xz', 'iso'],
    document: ['pdf', 'epub', 'mobi', 'doc', 'docx', 'xls', 'xlsx', 'ppt', 'pptx', 'txt'],
    image: ['jpg', 'jpeg', 'png', 'gif', 'webp', 'avif', 'svg', 'bmp'],
    program: ['exe', 'msi', 'dmg', 'pkg', 'deb', 'rpm', 'apk']
  };

  function safeUrl(raw) {
    try { return new URL(raw); } catch (e) { return null; }
  }

  function extensionOf(rawUrl) {
    var u = safeUrl(rawUrl);
    var path = u ? u.pathname : String(rawUrl || '');
    var last = path.split('/').pop() || '';
    var dot = last.lastIndexOf('.');
    if (dot <= 0 || dot === last.length - 1) return '';
    return last.slice(dot + 1).toLowerCase();
  }

  function filenameFromUrl(rawUrl) {
    var u = safeUrl(rawUrl);
    if (!u) return '';
    var last = (u.pathname.split('/').pop() || '');
    try { last = decodeURIComponent(last); } catch (e) { /* keep raw */ }
    return last;
  }

  function hostnameOf(rawUrl) {
    var u = safeUrl(rawUrl);
    return u ? u.hostname.toLowerCase() : '';
  }

  function isHttpUrl(rawUrl) {
    var u = safeUrl(rawUrl);
    return !!u && (u.protocol === 'http:' || u.protocol === 'https:');
  }

  /*
   * Classify a response as media, or return null.
   * Signals, in order: manifest content-types, video/* and audio/*
   * content-types, then a known media extension in the URL path.
   * Segment URLs (.ts/.m4s/...) always return null here; the caller also
   * suppresses segment-looking URLs once a manifest exists for the tab.
   */
  function classifyMedia(rawUrl, contentType) {
    if (!isHttpUrl(rawUrl)) return null;
    var ext = extensionOf(rawUrl);
    if (SEGMENT_EXTS[ext]) return null;
    var type = String(contentType || '').split(';')[0].trim().toLowerCase();
    if (TYPE_KIND[type]) return { kind: TYPE_KIND[type], ext: ext, contentType: type };
    if (type.indexOf('video/') === 0) return { kind: 'video', ext: ext, contentType: type };
    if (type.indexOf('audio/') === 0) return { kind: 'audio', ext: ext, contentType: type };
    // Generic types (octet-stream, text/plain, missing) fall back to the
    // extension, which is how many CDNs serve .m3u8/.mp4 files.
    if (EXT_KIND[ext]) return { kind: EXT_KIND[ext], ext: ext, contentType: type };
    return null;
  }

  /*
   * Heuristic: does this URL look like a stream segment rather than a
   * standalone file? Used to avoid registering hundreds of chunks when a
   * player fetches e.g. seg-000123.mp4 / chunk_45.m4v style pieces.
   * Conservative: only matches when a manifest is already known for the
   * tab (caller passes hasManifest), or for unmistakable segment names.
   */
  function looksLikeSegment(rawUrl, hasManifest) {
    var name = filenameFromUrl(rawUrl).toLowerCase();
    if (!name) return false;
    if (/(^|[-_.])(seg|segment|chunk|frag|fragment|part)[-_.]?\d+/.test(name)) return true;
    if (hasManifest && /[-_.]\d{3,}\.(mp4|m4v|webm|mp3|m4a|aac)$/.test(name)) return true;
    return false;
  }

  // Should a browser download be offered to PhantomDM?
  function isCapturableDownload(rawUrl, mime, filename) {
    if (!isHttpUrl(rawUrl)) return false;
    var ext = extensionOf(filename || '') || extensionOf(rawUrl);
    if (CAPTURABLE_EXTS[ext]) return true;
    var type = String(mime || '').split(';')[0].trim().toLowerCase();
    if (type.indexOf('video/') === 0 || type.indexOf('audio/') === 0) return true;
    return type === 'application/octet-stream' ||
           type === 'application/zip' ||
           type === 'application/pdf' ||
           type === 'application/x-msdownload' ||
           type === 'application/vnd.microsoft.portable-executable';
  }

  /*
   * Quality/resolution hint parsed ONLY from a name that already states it
   * (e.g. "movie-1080p.mp4", "1920x1080.m3u8"). Returns null otherwise —
   * the UI must show nothing rather than guess.
   */
  function qualityHintFromName(name) {
    var s = String(name || '');
    var dim = s.match(/\b(\d{3,4})x(\d{3,4})\b/);
    if (dim) return { width: +dim[1], height: +dim[2], label: dim[1] + 'x' + dim[2], source: 'name' };
    var p = s.match(/\b(2160|1440|1080|720|576|480|360|240)p\b/i);
    if (p) return { width: null, height: +p[1], label: p[1] + 'p', source: 'name' };
    return null;
  }

  // Dedupe key: same media URL (fragment ignored). Query strings are kept —
  // signed CDN URLs differ by query and are not safely mergeable.
  function dedupeKey(rawUrl, kind) {
    var u = safeUrl(rawUrl);
    if (!u) return String(rawUrl) + '|' + kind;
    u.hash = '';
    return u.href + '|' + kind;
  }

  // Items from the same tab+page share a group so the app can present
  // e.g. a video, its audio track and subtitles together.
  function groupIdFor(tabId, pageUrl) {
    return 'tab' + tabId + ':' + (hostnameOf(pageUrl) || 'page');
  }

  function formatBytes(n) {
    if (n == null || !isFinite(n) || n < 0) return '';
    var units = ['B', 'KB', 'MB', 'GB', 'TB'];
    var i = 0;
    while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
    return (i === 0 ? String(n) : n.toFixed(1)) + ' ' + units[i];
  }

  // Site allow/block matching: entry "example.com" matches the host and
  // its subdomains.
  function hostMatchesList(host, list) {
    if (!host || !list) return false;
    for (var i = 0; i < list.length; i++) {
      var entry = String(list[i] || '').trim().toLowerCase();
      if (!entry) continue;
      if (host === entry || host.endsWith('.' + entry)) return true;
    }
    return false;
  }

  global.PhantomDetect = {
    EXT_KIND: EXT_KIND,
    LINK_GROUPS: LINK_GROUPS,
    classifyMedia: classifyMedia,
    looksLikeSegment: looksLikeSegment,
    isCapturableDownload: isCapturableDownload,
    qualityHintFromName: qualityHintFromName,
    dedupeKey: dedupeKey,
    groupIdFor: groupIdFor,
    extensionOf: extensionOf,
    filenameFromUrl: filenameFromUrl,
    hostnameOf: hostnameOf,
    isHttpUrl: isHttpUrl,
    formatBytes: formatBytes,
    hostMatchesList: hostMatchesList
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
