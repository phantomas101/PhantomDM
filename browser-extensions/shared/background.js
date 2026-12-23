/*
 * PhantomDM extension — background (Chrome/Edge MV3 service worker,
 * Firefox MV2 background page). One file serves both browsers:
 *   - Chrome/Edge: manifest loads this as the service worker; it pulls in
 *     detection.js via importScripts.
 *   - Firefox: manifest lists detection.js before this file.
 * An identical copy lives in ../Chrome/ and ../Firefox/ (no bundler);
 * edit shared/ then copy over — see ../README.md.
 *
 * Privacy: observes response headers only to spot media files. Never reads
 * response bodies, cookies, or credentials; stores no history. The only
 * data leaving the browser goes to the local PhantomDM app over Native
 * Messaging (com.phantomdm.host), and only for items the user acts on
 * (or downloads the user started, per their capture setting).
 */
'use strict';

if (typeof importScripts === 'function') {
  try { importScripts('detection.js'); } catch (e) { /* already loaded */ }
}

var IS_FIREFOX = typeof browser !== 'undefined' && !!browser.runtime;
var api = IS_FIREFOX ? browser : chrome;
var D = globalThis.PhantomDetect;
var HOST_NAME = 'com.phantomdm.host';
var ACTION = api.action || api.browserAction; // MV3 vs MV2

/* ---------------- settings ---------------- */

var DEFAULT_SETTINGS = {
  captureMode: 'ask',        // 'ask' | 'always' | 'never'
  minSizeMB: 0,              // ignore browser downloads smaller than this
  siteCapture: {},           // hostname -> true/false (per-site toggle)
  allowlist: [],             // if non-empty, capture only on these hosts
  blocklist: [],             // never capture on these hosts
  hiddenSites: {}            // hostname -> true (floating button hidden)
};
var settings = Object.assign({}, DEFAULT_SETTINGS);

function loadSettings() {
  return api.storage.local.get(DEFAULT_SETTINGS).then(function (got) {
    settings = Object.assign({}, DEFAULT_SETTINGS, got || {});
  }).catch(function () { /* keep defaults */ });
}
loadSettings();
if (api.storage.onChanged) {
  api.storage.onChanged.addListener(function (changes, area) {
    if (area === 'local') loadSettings();
  });
}

function captureEnabledFor(host) {
  if (!host) return false;
  if (D.hostMatchesList(host, settings.blocklist)) return false;
  if (settings.allowlist.length && !D.hostMatchesList(host, settings.allowlist)) return false;
  if (Object.prototype.hasOwnProperty.call(settings.siteCapture, host)) {
    return !!settings.siteCapture[host];
  }
  return true;
}

/* ---------------- native host ---------------- */

// One-shot Native Messaging: the browser starts PhantomDM.NativeHost.exe,
// delivers one JSON message, and returns its single JSON reply.
// Resolves {ok:true,...} / {ok:false,error} — never rejects.
function sendToHost(message) {
  var timeout = new Promise(function (resolve) {
    setTimeout(function () {
      resolve({ ok: false, error: 'PhantomDM host did not reply in time.' });
    }, 6000);
  });
  var call;
  try {
    call = Promise.resolve(api.runtime.sendNativeMessage(HOST_NAME, message));
  } catch (e) {
    return Promise.resolve({ ok: false, error: String(e && e.message || e) });
  }
  return Promise.race([call, timeout]).then(function (reply) {
    if (reply && typeof reply === 'object') return reply;
    return { ok: false, error: 'Empty reply from PhantomDM host.' };
  }).catch(function (e) {
    // Host not installed / not registered / app missing. Callers must let
    // the browser download proceed untouched in this case.
    return { ok: false, error: String(e && e.message || e) };
  });
}

function pingHost() {
  return sendToHost({ type: 'ping' }).then(function (r) {
    return { connected: !!r.ok, error: r.ok ? '' : (r.error || 'unreachable') };
  });
}

function notify(title, message) {
  try {
    api.notifications.create('phantomdm-' + Date.now(), {
      type: 'basic',
      iconUrl: 'icons/icon128.png',
      title: title,
      message: message
    }).catch(function () { /* notifications are best-effort */ });
  } catch (e) { /* ignore */ }
}

/* ---------------- per-tab media registry ---------------- */

// tabId -> { pageUrl, pageTitle, items: Map<dedupeKey,item>, hasManifest }
var tabsMedia = new Map();
// requestId -> { referer, userAgent } captured from request headers only.
var requestMeta = new Map();
var notifyTimers = new Map();

function tabEntry(tabId) {
  var entry = tabsMedia.get(tabId);
  if (!entry) {
    entry = { pageUrl: '', pageTitle: '', items: new Map(), hasManifest: false };
    tabsMedia.set(tabId, entry);
  }
  return entry;
}

function publicItems(entry) {
  return Array.from(entry.items.values()).map(function (it) {
    return {
      url: it.url, kind: it.kind, contentType: it.contentType || '',
      size: it.size, filename: it.filename, width: it.width, height: it.height,
      bitrate: it.bitrate, thumbnailUrl: it.thumbnailUrl || '',
      referer: it.referer || '', userAgent: it.userAgent || '',
      groupId: it.groupId, qualityLabel: it.qualityLabel || ''
    };
  });
}

function updateBadge(tabId) {
  var entry = tabsMedia.get(tabId);
  var count = entry ? entry.items.size : 0;
  try {
    ACTION.setBadgeText({ tabId: tabId, text: count ? String(Math.min(count, 99)) : '' });
    if (ACTION.setBadgeBackgroundColor) {
      ACTION.setBadgeBackgroundColor({ tabId: tabId, color: '#5b3df5' });
    }
  } catch (e) { /* tab may be gone */ }
}

function pushMediaToTab(tabId) {
  // Throttle: players can fire many requests in a burst.
  if (notifyTimers.has(tabId)) return;
  notifyTimers.set(tabId, setTimeout(function () {
    notifyTimers.delete(tabId);
    var entry = tabsMedia.get(tabId);
    if (!entry) return;
    api.tabs.sendMessage(tabId, {
      type: 'media-updated',
      pageUrl: entry.pageUrl,
      items: publicItems(entry)
    }).catch(function () { /* no content script on this page */ });
    updateBadge(tabId);
  }, 400));
}

function registerMedia(tabId, url, classified, size, meta) {
  if (tabId == null || tabId < 0) return;
  var entry = tabEntry(tabId);
  if (classified.kind === 'hls' || classified.kind === 'dash') entry.hasManifest = true;
  if (D.looksLikeSegment(url, entry.hasManifest)) return;

  var key = D.dedupeKey(url, classified.kind);
  var existing = entry.items.get(key);
  var filename = D.filenameFromUrl(url);
  var hint = D.qualityHintFromName(filename);
  if (existing) {
    if (size != null) existing.size = size;
    if (classified.contentType) existing.contentType = classified.contentType;
    if (meta.referer) existing.referer = meta.referer;
    if (meta.userAgent) existing.userAgent = meta.userAgent;
  } else {
    entry.items.set(key, {
      url: url,
      kind: classified.kind,
      contentType: classified.contentType || '',
      size: (size == null ? null : size),
      filename: filename,
      // Width/height only from a name that states them; never guessed.
      width: hint ? hint.width : null,
      height: hint ? hint.height : null,
      qualityLabel: hint ? hint.label + ' (from file name)' : '',
      bitrate: null,
      thumbnailUrl: '',
      referer: meta.referer || '',
      userAgent: meta.userAgent || '',
      groupId: D.groupIdFor(tabId, entry.pageUrl || meta.pageUrl || '')
    });
  }
  pushMediaToTab(tabId);
}

/* ---------------- webRequest observation ----------------
 * Observation only (no blocking, no body access — MV3 cannot read bodies
 * and we do not want them). This sees subframe/iframe and dynamically
 * loaded (JS-injected) media requests too, because it watches the network
 * layer, not the DOM. It cannot see inside cross-origin iframe DOMs;
 * that is a content-script limit, not a network limit.
 */

var headerSpec = IS_FIREFOX ? ['requestHeaders'] : ['requestHeaders', 'extraHeaders'];
api.webRequest.onBeforeSendHeaders.addListener(function (details) {
  var meta = { referer: '', userAgent: '' };
  (details.requestHeaders || []).forEach(function (h) {
    var name = h.name.toLowerCase();
    if (name === 'referer') meta.referer = h.value;
    else if (name === 'user-agent') meta.userAgent = h.value;
    // Deliberately nothing else: no Cookie/Authorization capture, ever.
  });
  if (requestMeta.size > 500) requestMeta.clear();
  requestMeta.set(details.requestId, meta);
}, { urls: ['<all_urls>'] }, headerSpec);

var responseSpec = IS_FIREFOX ? ['responseHeaders'] : ['responseHeaders', 'extraHeaders'];
api.webRequest.onHeadersReceived.addListener(function (details) {
  if (details.tabId == null || details.tabId < 0) return;
  var contentType = '';
  var size = null;
  (details.responseHeaders || []).forEach(function (h) {
    var name = h.name.toLowerCase();
    if (name === 'content-type') contentType = h.value;
    else if (name === 'content-length') {
      var n = parseInt(h.value, 10);
      if (isFinite(n)) size = n;
    }
  });
  var classified = D.classifyMedia(details.url, contentType);
  if (!classified) return;
  var meta = requestMeta.get(details.requestId) || {};
  registerMedia(details.tabId, details.url, classified, size, meta);
}, { urls: ['<all_urls>'] }, responseSpec);

// Manifests are worth registering the moment they are requested, even if
// the server labels them with a generic content type.
api.webRequest.onBeforeRequest.addListener(function (details) {
  if (details.tabId == null || details.tabId < 0) return;
  var ext = D.extensionOf(details.url);
  if (ext !== 'm3u8' && ext !== 'mpd') return;
  var classified = D.classifyMedia(details.url, '');
  if (classified) registerMedia(details.tabId, details.url, classified, null, {});
}, { urls: ['<all_urls>'] });

function forgetRequest(details) { requestMeta.delete(details.requestId); }
api.webRequest.onCompleted.addListener(forgetRequest, { urls: ['<all_urls>'] });
api.webRequest.onErrorOccurred.addListener(forgetRequest, { urls: ['<all_urls>'] });

/* ---------------- tab lifecycle ---------------- */

api.tabs.onUpdated.addListener(function (tabId, changeInfo, tab) {
  var entry = tabEntry(tabId);
  if (changeInfo.url && entry.pageUrl && changeInfo.url !== entry.pageUrl) {
    entry.items.clear();
    entry.hasManifest = false;
    updateBadge(tabId);
  }
  if (tab) {
    entry.pageUrl = tab.url || entry.pageUrl;
    entry.pageTitle = tab.title || entry.pageTitle;
  }
  refreshSiteMenu(tab);
});
api.tabs.onRemoved.addListener(function (tabId) { tabsMedia.delete(tabId); });
api.tabs.onActivated.addListener(function (info) {
  api.tabs.get(info.tabId).then(refreshSiteMenu).catch(function () {});
});

function refreshSiteMenu(tab) {
  if (!tab || !tab.url) return;
  try {
    api.contextMenus.update('phantomdm-site-toggle', {
      checked: captureEnabledFor(D.hostnameOf(tab.url))
    }).catch(function () {});
  } catch (e) { /* menu not created yet */ }
}

/* ---------------- browser-download capture ----------------
 * Rule: the browser download is cancelled ONLY after the host confirms
 * {ok:true}. If the host is missing/slow/refuses, the browser download
 * is resumed and proceeds exactly as if we were not installed.
 */

var pendingAsks = new Map(); // notificationId -> {downloadId, timer, decide}

function resumeBrowserDownload(id) {
  return api.downloads.resume(id).catch(function () {});
}

function handToHost(item, pageInfo) {
  return sendToHost({
    type: 'download-request',
    url: item.finalUrl || item.url,
    pageUrl: pageInfo.pageUrl || '',
    pageTitle: pageInfo.pageTitle || '',
    referer: item.referrer || pageInfo.pageUrl || '',
    userAgent: navigator.userAgent,
    filename: item.filename ? item.filename.split(/[\\/]/).pop() : D.filenameFromUrl(item.url)
  });
}

function captureDownload(item, pageInfo) {
  // Pause first so we do not download twice; verify it really paused and
  // has not already finished (tiny files can complete before we act —
  // those are left alone rather than duplicated).
  return api.downloads.pause(item.id).then(function () {
    return api.downloads.search({ id: item.id });
  }).then(function (found) {
    var current = found && found[0];
    if (!current || current.state !== 'in_progress' || !current.paused) {
      return { captured: false, reason: 'already-finished' };
    }
    return handToHost(current, pageInfo).then(function (reply) {
      if (reply.ok) {
        return api.downloads.cancel(item.id)
          .then(function () { return api.downloads.erase({ id: item.id }); })
          .catch(function () {})
          .then(function () { return { captured: true }; });
      }
      return resumeBrowserDownload(item.id).then(function () {
        notify('PhantomDM unavailable',
          'The browser will download this file instead. (' + (reply.error || 'host error') + ')');
        return { captured: false, reason: reply.error || 'host-error' };
      });
    });
  }).catch(function () {
    return resumeBrowserDownload(item.id).then(function () {
      return { captured: false, reason: 'pause-failed' };
    });
  });
}

function askThenCapture(item, pageInfo) {
  return api.downloads.pause(item.id).then(function () {
    return api.downloads.search({ id: item.id });
  }).then(function (found) {
    var current = found && found[0];
    if (!current || current.state !== 'in_progress' || !current.paused) return;
    var name = (current.filename || D.filenameFromUrl(current.url) || 'this file')
      .split(/[\\/]/).pop();

    var decide = function (yes) {
      if (!yes) { resumeBrowserDownload(item.id); return; }
      handToHost(current, pageInfo).then(function (reply) {
        if (reply.ok) {
          api.downloads.cancel(item.id)
            .then(function () { return api.downloads.erase({ id: item.id }); })
            .catch(function () {});
        } else {
          resumeBrowserDownload(item.id);
          notify('PhantomDM unavailable',
            'The browser will download this file instead. (' + (reply.error || 'host error') + ')');
        }
      });
    };

    if (IS_FIREFOX) {
      // Firefox notifications have no reliable action buttons, so ask in
      // the page via the content script. If no page can be asked, let the
      // browser download proceed (never hold a file hostage).
      api.tabs.query({ active: true, currentWindow: true }).then(function (tabs) {
        if (!tabs[0]) throw new Error('no tab');
        return api.tabs.sendMessage(tabs[0].id, { type: 'confirm-capture', filename: name });
      }).then(function (answer) {
        decide(!!(answer && answer.yes));
      }).catch(function () { resumeBrowserDownload(item.id); });
      return;
    }

    var notifId = 'phantomdm-ask-' + item.id + '-' + Date.now();
    var timer = setTimeout(function () {
      pendingAsks.delete(notifId);
      api.notifications.clear(notifId).catch(function () {});
      resumeBrowserDownload(item.id); // no answer -> browser keeps it
    }, 30000);
    pendingAsks.set(notifId, { timer: timer, decide: decide });
    api.notifications.create(notifId, {
      type: 'basic',
      iconUrl: 'icons/icon128.png',
      title: 'Download with PhantomDM?',
      message: name,
      buttons: [{ title: 'Yes, use PhantomDM' }, { title: 'No, use browser' }],
      requireInteraction: true
    }).catch(function () {
      clearTimeout(timer);
      pendingAsks.delete(notifId);
      resumeBrowserDownload(item.id);
    });
  }).catch(function () { resumeBrowserDownload(item.id); });
}

if (api.notifications.onButtonClicked) {
  api.notifications.onButtonClicked.addListener(function (notifId, buttonIndex) {
    var pending = pendingAsks.get(notifId);
    if (!pending) return;
    pendingAsks.delete(notifId);
    clearTimeout(pending.timer);
    api.notifications.clear(notifId).catch(function () {});
    pending.decide(buttonIndex === 0);
  });
}
if (api.notifications.onClosed) {
  api.notifications.onClosed.addListener(function (notifId) {
    var pending = pendingAsks.get(notifId);
    if (!pending) return;
    pendingAsks.delete(notifId);
    clearTimeout(pending.timer);
    pending.decide(false);
  });
}

api.downloads.onCreated.addListener(function (item) {
  var url = item.finalUrl || item.url;
  if (!D.isCapturableDownload(url, item.mime, item.filename)) return;
  if (settings.captureMode === 'never') return;
  var host = D.hostnameOf(item.referrer || url);
  if (!captureEnabledFor(host) && !captureEnabledFor(D.hostnameOf(url))) return;
  var size = item.totalBytes > 0 ? item.totalBytes : item.fileSize;
  if (settings.minSizeMB > 0 && size > 0 && size < settings.minSizeMB * 1024 * 1024) return;

  // Page context: best effort from the active tab.
  api.tabs.query({ active: true, currentWindow: true }).then(function (tabs) {
    var tab = tabs[0] || {};
    var pageInfo = { pageUrl: tab.url || item.referrer || '', pageTitle: tab.title || '' };
    if (settings.captureMode === 'always') return captureDownload(item, pageInfo);
    return askThenCapture(item, pageInfo);
  }).catch(function () { /* leave browser download untouched */ });
});

// Chrome/Edge only: note the determined filename/mime early. We do not
// rename anything; the decision happens in onCreated above.
if (api.downloads.onDeterminingFilename) {
  api.downloads.onDeterminingFilename.addListener(function (item, suggest) {
    suggest(); // keep the browser's suggested name
  });
}

/* ---------------- context menus ---------------- */

function createMenus() {
  var menus = [
    { id: 'phantomdm-link', title: 'Download with PhantomDM', contexts: ['link'] },
    { id: 'phantomdm-media', title: 'Download with PhantomDM', contexts: ['video', 'audio', 'image'] },
    { id: 'phantomdm-page', title: 'Download this page file with PhantomDM', contexts: ['page'] },
    { id: 'phantomdm-grab-all', title: 'Download all links with PhantomDM', contexts: ['page'] },
    { id: 'phantomdm-grab-selected', title: 'Download selected links with PhantomDM', contexts: ['selection'] },
    { id: 'phantomdm-grab-media', title: 'Download images/videos on page with PhantomDM', contexts: ['page'] },
    { id: 'phantomdm-inspector', title: 'Open Media Inspector', contexts: ['page', 'video', 'audio'] },
    { id: 'phantomdm-site-toggle', title: 'Capture downloads on this site', contexts: ['page'], type: 'checkbox', checked: true }
  ];
  menus.forEach(function (m) {
    try {
      var p = api.contextMenus.create(m);
      if (p && p.catch) p.catch(function () { /* already exists */ });
    } catch (e) { /* duplicate on restart */ }
  });
}
api.runtime.onInstalled.addListener(createMenus);
createMenus(); // service workers restart; creating again is harmless

function collectFromTab(tabId, message) {
  return api.tabs.sendMessage(tabId, message).catch(function () { return null; });
}

function sendLinkGrabber(pageUrl, pageTitle, links) {
  var clean = (links || []).filter(function (l) { return l && D.isHttpUrl(l.url); })
    .map(function (l) { return { url: l.url, text: String(l.text || '').slice(0, 200) }; });
  if (!clean.length) {
    notify('PhantomDM', 'No downloadable links were found.');
    return Promise.resolve({ ok: false, error: 'no-links' });
  }
  return sendToHost({ type: 'link-grabber', pageUrl: pageUrl, pageTitle: pageTitle, links: clean })
    .then(function (reply) {
      notify('PhantomDM', reply.ok
        ? clean.length + ' link(s) sent to PhantomDM.'
        : 'Could not reach PhantomDM: ' + (reply.error || 'host error'));
      return reply;
    });
}

function sendMediaDetected(tab) {
  var entry = tabEntry(tab.id);
  entry.pageUrl = tab.url || entry.pageUrl;
  entry.pageTitle = tab.title || entry.pageTitle;
  return sendToHost({
    type: 'media-detected',
    pageUrl: entry.pageUrl,
    pageTitle: entry.pageTitle,
    items: publicItems(entry)
  }).then(function (reply) {
    if (!reply.ok) notify('PhantomDM unavailable', reply.error || 'host error');
    return reply;
  });
}

api.contextMenus.onClicked.addListener(function (info, tab) {
  if (!tab) return;
  var pageInfo = { pageUrl: tab.url || '', pageTitle: tab.title || '' };
  switch (info.menuItemId) {
    case 'phantomdm-link':
    case 'phantomdm-media':
    case 'phantomdm-page': {
      var url = info.linkUrl || info.srcUrl || info.pageUrl;
      if (!D.isHttpUrl(url)) return;
      sendToHost({
        type: 'download-request', url: url,
        pageUrl: pageInfo.pageUrl, pageTitle: pageInfo.pageTitle,
        referer: pageInfo.pageUrl, userAgent: navigator.userAgent,
        filename: D.filenameFromUrl(url)
      }).then(function (reply) {
        if (!reply.ok) notify('PhantomDM unavailable', reply.error || 'host error');
      });
      break;
    }
    case 'phantomdm-grab-all':
      collectFromTab(tab.id, { type: 'collect-links' }).then(function (res) {
        sendLinkGrabber(pageInfo.pageUrl, pageInfo.pageTitle, res && res.links);
      });
      break;
    case 'phantomdm-grab-selected':
      collectFromTab(tab.id, { type: 'collect-selected-links' }).then(function (res) {
        sendLinkGrabber(pageInfo.pageUrl, pageInfo.pageTitle, res && res.links);
      });
      break;
    case 'phantomdm-grab-media':
      // Lawful direct files only: <img>/<video>/<audio> sources the page
      // itself exposes. No stream ripping beyond detected manifests.
      collectFromTab(tab.id, { type: 'collect-page-media' }).then(function (res) {
        var links = ((res && res.items) || []).map(function (it) {
          return { url: it.url, text: it.kind || '' };
        });
        sendLinkGrabber(pageInfo.pageUrl, pageInfo.pageTitle, links);
      });
      break;
    case 'phantomdm-inspector':
      sendMediaDetected(tab);
      break;
    case 'phantomdm-site-toggle': {
      var host = D.hostnameOf(tab.url || '');
      if (!host) return;
      settings.siteCapture[host] = !!info.checked;
      api.storage.local.set({ siteCapture: settings.siteCapture }).catch(function () {});
      break;
    }
  }
});

/* ---------------- messages from popup / content / options ---------------- */

api.runtime.onMessage.addListener(function (message, sender, sendResponse) {
  if (!message || !message.type) return false;
  var respond = function (value) { try { sendResponse(value); } catch (e) {} };

  switch (message.type) {
    case 'ping-host':
      pingHost().then(respond);
      return true;

    case 'get-state': {
      var tabId = message.tabId != null ? message.tabId
        : (sender.tab ? sender.tab.id : null);
      var finish = function (tab) {
        var entry = tabId != null ? tabEntry(tabId) : { items: new Map(), pageUrl: '', pageTitle: '' };
        respond({
          items: publicItems(entry),
          pageUrl: (tab && tab.url) || entry.pageUrl || '',
          pageTitle: (tab && tab.title) || entry.pageTitle || '',
          host: D.hostnameOf((tab && tab.url) || entry.pageUrl || ''),
          captureEnabled: captureEnabledFor(D.hostnameOf((tab && tab.url) || entry.pageUrl || '')),
          settings: settings,
          extensionId: api.runtime.id
        });
      };
      if (tabId != null) api.tabs.get(tabId).then(finish).catch(function () { finish(null); });
      else finish(null);
      return true;
    }

    case 'download-item': {
      var it = message.item || {};
      sendToHost({
        type: 'download-request',
        url: it.url,
        pageUrl: message.pageUrl || '',
        pageTitle: message.pageTitle || '',
        referer: it.referer || message.pageUrl || '',
        userAgent: it.userAgent || navigator.userAgent,
        filename: it.filename || D.filenameFromUrl(it.url || '')
      }).then(respond);
      return true;
    }

    case 'send-link-grabber':
      sendLinkGrabber(message.pageUrl || '', message.pageTitle || '', message.links)
        .then(respond);
      return true;

    case 'collect-links':
      collectFromTab(message.tabId, { type: 'collect-links' }).then(function (res) {
        respond(res || { links: [] });
      });
      return true;

    case 'open-inspector': {
      var inspectorTabId = message.tabId != null ? message.tabId
        : (sender.tab ? sender.tab.id : null);
      if (inspectorTabId == null) { respond({ ok: false, error: 'no tab' }); return false; }
      api.tabs.get(inspectorTabId).then(sendMediaDetected).then(respond)
        .catch(function (e) { respond({ ok: false, error: String(e && e.message || e) }); });
      return true;
    }

    case 'set-site-capture': {
      if (message.host) {
        settings.siteCapture[message.host] = !!message.enabled;
        api.storage.local.set({ siteCapture: settings.siteCapture })
          .then(function () { respond({ ok: true }); })
          .catch(function () { respond({ ok: false }); });
        return true;
      }
      respond({ ok: false });
      return false;
    }

    case 'hide-site': {
      if (message.host) {
        settings.hiddenSites[message.host] = true;
        api.storage.local.set({ hiddenSites: settings.hiddenSites })
          .then(function () { respond({ ok: true }); })
          .catch(function () { respond({ ok: false }); });
        return true;
      }
      respond({ ok: false });
      return false;
    }

    default:
      return false;
  }
});
