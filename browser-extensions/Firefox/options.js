/*
 * PhantomDM extension — options page.
 * Identical copy in Chrome/ and Firefox/ (see ../README.md).
 */
'use strict';

(function () {
  var api = (typeof browser !== 'undefined' && browser.runtime) ? browser : chrome;
  var DEFAULTS = {
    captureMode: 'ask', minSizeMB: 0, allowlist: [], blocklist: []
  };

  function $(id) { return document.getElementById(id); }
  function lines(id) {
    return $(id).value.split('\n')
      .map(function (s) { return s.trim().toLowerCase(); })
      .filter(Boolean);
  }

  document.addEventListener('DOMContentLoaded', function () {
    $('extension-id').textContent = api.runtime.id || '—';

    api.storage.local.get(DEFAULTS).then(function (got) {
      var s = Object.assign({}, DEFAULTS, got || {});
      document.querySelectorAll('input[name="capture-mode"]').forEach(function (r) {
        r.checked = r.value === s.captureMode;
      });
      $('min-size').value = s.minSizeMB;
      $('allowlist').value = (s.allowlist || []).join('\n');
      $('blocklist').value = (s.blocklist || []).join('\n');
    }).catch(function () {});

    api.runtime.sendMessage({ type: 'ping-host' }).then(function (res) {
      $('host-status').textContent = res && res.connected
        ? '● PhantomDM app is reachable.'
        : '● PhantomDM app is not reachable: ' + ((res && res.error) || 'unknown error');
    }).catch(function () {
      $('host-status').textContent = '● Could not check the PhantomDM app.';
    });

    $('save').addEventListener('click', function () {
      var mode = document.querySelector('input[name="capture-mode"]:checked');
      api.storage.local.set({
        captureMode: mode ? mode.value : 'ask',
        minSizeMB: Math.max(0, parseFloat($('min-size').value) || 0),
        allowlist: lines('allowlist'),
        blocklist: lines('blocklist')
      }).then(function () {
        $('saved').textContent = 'Saved ✓';
        setTimeout(function () { $('saved').textContent = ''; }, 2000);
      }).catch(function () {
        $('saved').textContent = 'Could not save.';
      });
    });
  });
})();
