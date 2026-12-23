/*
 * PhantomDM extension — content script.
 * Shows a floating button + panel (inside a shadow root, so page CSS and
 * the player are untouched) when the background script has detected media
 * on this page. Also collects links / page media for the link grabber.
 * Reads only what the page itself exposes (anchors, media elements,
 * og:image / video poster). Sends nothing anywhere except, on user click,
 * to the extension background which forwards to the local PhantomDM app.
 */
'use strict';

(function () {
  var api = (typeof browser !== 'undefined' && browser.runtime) ? browser : chrome;
  var D = globalThis.PhantomDetect;
  if (!D || window.__phantomdmContentLoaded) return;
  window.__phantomdmContentLoaded = true;

  var items = [];
  var host = location.hostname.toLowerCase();
  var root = null;       // shadow root host element
  var shadow = null;
  var panelOpen = false;
  var hiddenForSite = false;

  api.storage.local.get({ hiddenSites: {} }).then(function (got) {
    hiddenForSite = !!(got.hiddenSites && got.hiddenSites[host]);
    render();
  }).catch(function () {});

  function pageThumbnail() {
    var og = document.querySelector('meta[property="og:image"]');
    if (og && og.content) return og.content;
    var video = document.querySelector('video[poster]');
    if (video && video.poster) return video.poster;
    return '';
  }

  function ensureRoot() {
    if (root) return;
    root = document.createElement('div');
    root.id = 'phantomdm-root';
    // Fixed, topmost, but pointer-events only on our own controls so the
    // page and its player keep working underneath.
    root.style.cssText = 'position:fixed;inset:auto 16px 16px auto;z-index:2147483647;' +
      'pointer-events:none;font-family:system-ui,Segoe UI,Arial,sans-serif;';
    shadow = root.attachShadow({ mode: 'closed' });
    (document.body || document.documentElement).appendChild(root);
  }

  var CSS =
    '.btn{pointer-events:auto;background:#5b3df5;color:#fff;border:0;border-radius:999px;' +
    'padding:10px 14px;font-size:13px;font-weight:600;cursor:pointer;box-shadow:0 4px 16px rgba(0,0,0,.35)}' +
    '.btn:hover{background:#4a2fd6}' +
    '.panel{pointer-events:auto;background:#17141f;color:#f2f0fa;border:1px solid #352d4d;' +
    'border-radius:12px;width:min(360px,90vw);max-height:60vh;overflow:auto;margin-bottom:10px;' +
    'box-shadow:0 10px 32px rgba(0,0,0,.45);padding:12px}' +
    '.head{display:flex;justify-content:space-between;align-items:center;margin-bottom:8px}' +
    '.head b{font-size:14px}.x{background:none;border:0;color:#bdb4d9;cursor:pointer;font-size:16px}' +
    '.row{display:flex;gap:10px;align-items:center;padding:8px 0;border-top:1px solid #2a2340}' +
    '.thumb{width:56px;height:36px;object-fit:cover;border-radius:6px;background:#241e38;flex:none}' +
    '.meta{flex:1;min-width:0}.name{font-size:12px;word-break:break-all}' +
    '.sub{font-size:11px;color:#a99fd0;margin-top:2px}' +
    '.dl{background:#5b3df5;color:#fff;border:0;border-radius:8px;padding:7px 10px;' +
    'font-size:12px;cursor:pointer;flex:none}.dl:disabled{opacity:.55;cursor:default}' +
    '.foot{margin-top:10px;display:flex;justify-content:space-between}' +
    '.link{background:none;border:0;color:#a99fd0;font-size:11px;cursor:pointer;text-decoration:underline}' +
    '.empty{font-size:12px;color:#a99fd0}';

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function itemSubline(it) {
    var parts = [it.kind.toUpperCase()];
    // Only facts we actually know: size from Content-Length, quality from
    // a name that states it. Nothing is estimated or invented.
    if (it.size != null) parts.push(D.formatBytes(it.size));
    if (it.qualityLabel) parts.push(it.qualityLabel);
    else if (it.width && it.height) parts.push(it.width + 'x' + it.height);
    if (it.bitrate) parts.push(Math.round(it.bitrate / 1000) + ' kbps');
    return parts.join(' · ');
  }

  function render() {
    if (hiddenForSite || !items.length) {
      if (root) root.remove();
      root = null; shadow = null; panelOpen = false;
      return;
    }
    ensureRoot();
    var thumb = pageThumbnail();
    var html = '<style>' + CSS + '</style>';
    if (panelOpen) {
      html += '<div class="panel" role="dialog" aria-label="PhantomDM detected media">' +
        '<div class="head"><b>PhantomDM — detected media (' + items.length + ')</b>' +
        '<button class="x" data-act="close" aria-label="Close">✕</button></div>';
      items.forEach(function (it, i) {
        var img = it.thumbnailUrl || thumb;
        html += '<div class="row">' +
          (img ? '<img class="thumb" src="' + esc(img) + '" alt="">' : '<div class="thumb"></div>') +
          '<div class="meta"><div class="name">' + esc(it.filename || it.url) + '</div>' +
          '<div class="sub">' + esc(itemSubline(it)) + '</div></div>' +
          '<button class="dl" data-act="dl" data-i="' + i + '">Download</button></div>';
      });
      html += '<div class="foot">' +
        '<button class="link" data-act="inspector">Open Media Inspector</button>' +
        '<button class="link" data-act="hide-site">Hide on this site</button></div></div>';
    }
    html += '<button class="btn" data-act="toggle">⬇ PhantomDM · ' + items.length + '</button>';
    shadow.innerHTML = html;
    shadow.querySelectorAll('[data-act]').forEach(function (el) {
      el.addEventListener('click', onAction);
    });
  }

  function onAction(ev) {
    var act = ev.currentTarget.getAttribute('data-act');
    if (act === 'toggle') { panelOpen = !panelOpen; render(); }
    else if (act === 'close') { panelOpen = false; render(); }
    else if (act === 'hide-site') {
      hiddenForSite = true;
      api.runtime.sendMessage({ type: 'hide-site', host: host }).catch(function () {});
      render();
    } else if (act === 'inspector') {
      // No tabId: the background resolves it from the message sender.
      api.runtime.sendMessage({ type: 'open-inspector' }).catch(function () {});
    } else if (act === 'dl') {
      var i = +ev.currentTarget.getAttribute('data-i');
      var btn = ev.currentTarget;
      btn.disabled = true;
      btn.textContent = 'Sending…';
      api.runtime.sendMessage({
        type: 'download-item',
        item: items[i],
        pageUrl: location.href,
        pageTitle: document.title
      }).then(function (reply) {
        btn.textContent = reply && reply.ok ? 'Queued ✓' : 'Failed';
        if (!(reply && reply.ok)) {
          btn.disabled = false;
          btn.title = (reply && reply.error) || 'PhantomDM unavailable';
        }
      }).catch(function () {
        btn.disabled = false;
        btn.textContent = 'Failed';
      });
    }
  }

  /* -------- collection helpers for the link grabber -------- */

  function collectLinks(anchors) {
    var seen = {};
    var links = [];
    anchors.forEach(function (a) {
      var url = a.href;
      if (!url || !D.isHttpUrl(url) || seen[url]) return;
      seen[url] = 1;
      links.push({ url: url, text: (a.textContent || '').trim().slice(0, 200) });
    });
    return links;
  }

  function collectPageMedia() {
    var seen = {};
    var out = [];
    function add(url, kind) {
      if (!url || !D.isHttpUrl(url) || seen[url]) return;
      seen[url] = 1;
      out.push({ url: url, kind: kind });
    }
    document.querySelectorAll('video, audio').forEach(function (el) {
      add(el.currentSrc || el.src, el.tagName.toLowerCase());
      el.querySelectorAll('source').forEach(function (s) { add(s.src, el.tagName.toLowerCase()); });
      el.querySelectorAll('track').forEach(function (t) { add(t.src, 'subtitle'); });
    });
    document.querySelectorAll('img').forEach(function (img) {
      add(img.currentSrc || img.src, 'image');
    });
    // Detected network media (manifests/direct files) belongs here too.
    items.forEach(function (it) { add(it.url, it.kind); });
    return out;
  }

  api.runtime.onMessage.addListener(function (message, sender, sendResponse) {
    if (!message || !message.type) return false;
    switch (message.type) {
      case 'media-updated':
        items = message.items || [];
        render();
        return false;
      case 'collect-links':
        sendResponse({ links: collectLinks(Array.from(document.querySelectorAll('a[href]'))) });
        return false;
      case 'collect-selected-links': {
        var sel = window.getSelection();
        var anchors = [];
        if (sel && sel.rangeCount) {
          document.querySelectorAll('a[href]').forEach(function (a) {
            if (sel.containsNode(a, true)) anchors.push(a);
          });
        }
        sendResponse({ links: collectLinks(anchors) });
        return false;
      }
      case 'collect-page-media':
        sendResponse({ items: collectPageMedia() });
        return false;
      case 'confirm-capture': {
        // Firefox ask-mode fallback (no notification buttons there).
        var yes = window.confirm(
          'Download "' + (message.filename || 'this file') + '" with PhantomDM?\n' +
          'OK = PhantomDM, Cancel = browser download.');
        sendResponse({ yes: yes });
        return false;
      }
      default:
        return false;
    }
  });

  // Ask the background what was already detected before we loaded
  // (e.g. media fetched during page load).
  api.runtime.sendMessage({ type: 'get-state' }).then(function (state) {
    if (state && state.items && state.items.length) {
      items = state.items;
      render();
    }
  }).catch(function () {});
})();
