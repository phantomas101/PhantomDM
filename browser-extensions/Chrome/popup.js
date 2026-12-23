/*
 * PhantomDM extension — popup.
 * Shows media detected on the current tab, the per-site capture toggle,
 * host connection status, and the link grabber with extension filters.
 * Identical copy in Chrome/ and Firefox/ (see ../README.md).
 */
'use strict';

(function () {
  var api = (typeof browser !== 'undefined' && browser.runtime) ? browser : chrome;
  var D = globalThis.PhantomDetect;
  var currentTab = null;
  var state = null;
  var grabbedLinks = [];

  function $(id) { return document.getElementById(id); }
  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function subline(it) {
    var parts = [it.kind.toUpperCase()];
    if (it.size != null) parts.push(D.formatBytes(it.size));
    if (it.qualityLabel) parts.push(it.qualityLabel);
    else if (it.width && it.height) parts.push(it.width + 'x' + it.height);
    return parts.join(' · ');
  }

  function renderMedia() {
    var list = $('media-list');
    if (!state || !state.items.length) {
      list.innerHTML = '<p class="muted">Nothing detected yet. Play a video or reload the page.</p>';
      return;
    }
    list.innerHTML = state.items.map(function (it, i) {
      return '<div class="row"><div class="meta">' +
        '<div class="name">' + esc(it.filename || it.url) + '</div>' +
        '<div class="sub">' + esc(subline(it)) + '</div></div>' +
        '<button data-dl="' + i + '">Download</button></div>';
    }).join('');
    list.querySelectorAll('[data-dl]').forEach(function (btn) {
      btn.addEventListener('click', function () {
        var it = state.items[+btn.getAttribute('data-dl')];
        btn.disabled = true;
        btn.textContent = 'Sending…';
        api.runtime.sendMessage({
          type: 'download-item', item: it,
          pageUrl: state.pageUrl, pageTitle: state.pageTitle
        }).then(function (reply) {
          btn.textContent = reply && reply.ok ? 'Queued ✓' : 'Failed';
          if (!(reply && reply.ok)) {
            btn.disabled = false;
            btn.title = (reply && reply.error) || 'PhantomDM unavailable';
          }
        }).catch(function () { btn.disabled = false; btn.textContent = 'Failed'; });
      });
    });
  }

  function renderGrabber() {
    var filters = $('grabber-filters');
    var groups = Object.keys(D.LINK_GROUPS);
    filters.innerHTML = groups.map(function (g) {
      return '<label><input type="checkbox" data-group="' + g + '" checked> ' + g + '</label>';
    }).join('') + '<label><input type="checkbox" data-group="other"> other</label>';
    filters.querySelectorAll('input').forEach(function (cb) {
      cb.addEventListener('change', renderGrabberList);
    });
    renderGrabberList();
  }

  function groupOf(url) {
    var ext = D.extensionOf(url);
    var groups = Object.keys(D.LINK_GROUPS);
    for (var i = 0; i < groups.length; i++) {
      if (D.LINK_GROUPS[groups[i]].indexOf(ext) !== -1) return groups[i];
    }
    return 'other';
  }

  function renderGrabberList() {
    var enabled = {};
    $('grabber-filters').querySelectorAll('input').forEach(function (cb) {
      enabled[cb.getAttribute('data-group')] = cb.checked;
    });
    var visible = grabbedLinks.filter(function (l) { return enabled[groupOf(l.url)]; });
    $('grabber-count').textContent =
      visible.length + ' of ' + grabbedLinks.length + ' links shown';
    $('grabber-list').innerHTML = visible.map(function (l) {
      var idx = grabbedLinks.indexOf(l);
      return '<label><input type="checkbox" data-link="' + idx + '" checked> ' +
        esc(l.text || D.filenameFromUrl(l.url) || l.url) +
        ' <span class="muted">(' + esc(D.extensionOf(l.url) || 'page') + ')</span></label>';
    }).join('') || '<p class="muted">No links match the selected types.</p>';
  }

  function init() {
    api.tabs.query({ active: true, currentWindow: true }).then(function (tabs) {
      currentTab = tabs[0];
      if (!currentTab) return;
      return api.runtime.sendMessage({ type: 'get-state', tabId: currentTab.id });
    }).then(function (got) {
      state = got;
      if (state) {
        $('site-host').textContent = state.host || 'this site';
        $('site-capture').checked = !!state.captureEnabled;
        renderMedia();
      }
    }).catch(function () {});

    api.runtime.sendMessage({ type: 'ping-host' }).then(function (res) {
      var el = $('host-status');
      if (res && res.connected) {
        el.textContent = '● PhantomDM connected';
        el.className = 'status ok';
      } else {
        el.textContent = '● PhantomDM not reachable';
        el.className = 'status bad';
        el.title = (res && res.error) ||
          'Install PhantomDM and make sure the native host is registered.';
      }
    }).catch(function () {});

    $('site-capture').addEventListener('change', function (ev) {
      if (!state || !state.host) return;
      api.runtime.sendMessage({
        type: 'set-site-capture', host: state.host, enabled: ev.target.checked
      }).catch(function () {});
    });

    $('open-inspector').addEventListener('click', function () {
      if (!currentTab) return;
      api.runtime.sendMessage({ type: 'open-inspector', tabId: currentTab.id })
        .catch(function () {});
    });

    $('grab-links').addEventListener('click', function () {
      if (!currentTab) return;
      api.runtime.sendMessage({ type: 'collect-links', tabId: currentTab.id })
        .then(function (res) {
          grabbedLinks = (res && res.links) || [];
          $('grabber').hidden = false;
          renderGrabber();
        }).catch(function () {});
    });

    $('grabber-send').addEventListener('click', function () {
      var selected = [];
      $('grabber-list').querySelectorAll('input[data-link]:checked').forEach(function (cb) {
        selected.push(grabbedLinks[+cb.getAttribute('data-link')]);
      });
      if (!selected.length || !state) return;
      api.runtime.sendMessage({
        type: 'send-link-grabber',
        pageUrl: state.pageUrl, pageTitle: state.pageTitle, links: selected
      }).then(function (reply) {
        $('grabber-count').textContent = reply && reply.ok
          ? selected.length + ' link(s) sent to PhantomDM.'
          : 'Failed: ' + ((reply && reply.error) || 'PhantomDM unavailable');
      }).catch(function () {});
    });

    $('open-options').addEventListener('click', function (ev) {
      ev.preventDefault();
      if (api.runtime.openOptionsPage) api.runtime.openOptionsPage();
    });
  }

  document.addEventListener('DOMContentLoaded', init);
})();
