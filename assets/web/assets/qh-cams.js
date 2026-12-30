/*
 * Quiet Home camera page for the Glasshouse Home page (Samsung Tizen port).
 * Opened from the "Cameras" tile of the Home Assistant row (Quiet Home calls qhCams.open()).
 * 2x2 grid of live cameras; arrows move, OK opens full screen, Left/Right in full screen
 * switches to the second lens, Back goes back. Streams are MJPEG relayed by Quiet Home
 * from Home Assistant (/api/qh/cam?s=<go2rtc stream>) and stop as soon as the page closes.
 */
(function () {
  var root = null, grid = null, full = null, cams = [], sel = 0, mode = 'closed', lens = 0, statTimer = null;

  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }
  function src(stream, i, m) { return 'http://127.0.0.1:' + (8151 + (i || 0)) + '/api/qh/cam?s=' + encodeURIComponent(stream) + '&m=' + (m || 'tile') + '&t=' + Date.now(); }

  function build() {
    if (root) return;
    var css = document.createElement('style');
    css.textContent =
      '#qhCams{position:fixed;left:0;top:0;right:0;bottom:0;background:#05070a;z-index:2147482000;display:none;' +
      'font-family:Manrope,sans-serif;color:#eef1f5}' +
      '#qhCams.on{display:block}' +
      '#qhCams .hd{position:absolute;left:72px;top:34px;font-size:34px;font-weight:600}' +
      '#qhCams .hd span{font-size:24px;font-weight:400;opacity:.55;margin-left:18px}' +
      '#qhCams .grid{position:absolute;left:72px;top:100px;right:72px;bottom:40px;display:grid;' +
      'grid-template-columns:1fr 1fr;grid-template-rows:1fr 1fr;gap:26px}' +
      '#qhCams .cell{position:relative;border-radius:22px;overflow:hidden;background:#11151b;' +
      'box-shadow:0 0 0 2px rgba(255,255,255,.06)}' +
      '#qhCams .cell.sel{box-shadow:0 0 0 4px #fff}' +
      '#qhCams img{position:absolute;left:0;top:0;width:100%;height:100%;object-fit:cover;background:#11151b}' +
      '#qhCams .lab{position:absolute;left:18px;bottom:14px;font-size:26px;font-weight:600;' +
      'text-shadow:0 1px 6px rgba(0,0,0,.8)}' +
      '#qhCams .fps{position:absolute;right:16px;top:12px;font-size:20px;opacity:.75;' +
      'background:rgba(0,0,0,.45);padding:3px 10px;border-radius:10px}' +
      '#qhCams .wait{position:absolute;left:0;right:0;top:45%;text-align:center;font-size:24px;opacity:.5}' +
      '#qhCams .full{position:absolute;left:0;top:0;right:0;bottom:0;display:none;background:#000}' +
      '#qhCams .full.on{display:block}' +
      '#qhCams .full img{object-fit:contain;background:#000}' +
      '#qhCams .full .lab{left:56px;bottom:40px;font-size:34px}' +
      '#qhCams .full .hint{position:absolute;right:56px;bottom:44px;font-size:24px;opacity:.7;' +
      'text-shadow:0 1px 6px rgba(0,0,0,.8)}' +
      '#qhCams .full .fps{right:40px;top:30px;font-size:22px}';
    document.head.appendChild(css);
    root = document.createElement('div');
    root.id = 'qhCams';
    root.innerHTML = '<div class="hd">Cameras<span>OK full screen · Back to close</span></div>' +
      '<div class="grid"></div><div class="full"></div>';
    document.body.appendChild(root);
    grid = root.querySelector('.grid');
    full = root.querySelector('.full');
  }

  function getJson(url, cb) {
    var x = new XMLHttpRequest();
    x.open('GET', url, true);
    x.onload = function () { try { cb(JSON.parse(x.responseText)); } catch (e) { cb(null); } };
    x.onerror = function () { cb(null); };
    x.send();
  }

  function stopAll() {
    var imgs = root ? root.querySelectorAll('img') : [];
    for (var i = 0; i < imgs.length; i++) { imgs[i].removeAttribute('src'); imgs[i].src = 'data:,'; }
  }

  function renderGrid() {
    var html = '';
    for (var i = 0; i < cams.length && i < 4; i++) {
      html += '<div class="cell' + (i === sel ? ' sel' : '') + '" data-i="' + i + '">' +
        '<div class="wait">Connecting…</div><img alt=""><div class="lab">' + esc(cams[i].label) + '</div>' +
        '<div class="fps" data-s="' + esc(cams[i].tile) + '"></div></div>';
    }
    grid.innerHTML = html;
    var imgs = grid.querySelectorAll('img');
    for (var j = 0; j < imgs.length; j++) imgs[j].src = src(cams[j].tile, j);
  }

  function markSel() {
    var cells = grid.querySelectorAll('.cell');
    for (var i = 0; i < cells.length; i++) cells[i].className = 'cell' + (i === sel ? ' sel' : '');
  }

  function openFull() {
    var c = cams[sel]; if (!c) return;
    lens = 0;
    stopAll();
    grid.innerHTML = '';
    mode = 'full';
    showLens();
    full.className = 'full on';
  }

  function showLens() {
    var c = cams[sel];
    var stream = lens === 1 && c.full2 ? c.full2 : c.full;
    full.innerHTML = '<img alt=""><div class="lab">' + esc(c.label) + (c.full2 ? ' · Lens ' + (lens + 1) : '') + '</div>' +
      '<div class="fps" data-s="' + esc(stream) + '"></div>' +
      '<div class="hint">' + (c.full2 ? '◀ ▶ switch lens · ' : '') + 'Back to grid</div>';
    full.querySelector('img').src = src(stream, 4 + lens, 'full');
  }

  function backToGrid() {
    stopAll();
    full.innerHTML = '';
    full.className = 'full';
    mode = 'grid';
    renderGrid();
  }

  function stats() {
    getJson('/api/qh/camstats', function (r) {
      if (!r || !r.streams || !root) return;
      var by = {};
      for (var i = 0; i < r.streams.length; i++) by[r.streams[i].stream] = r.streams[i];
      var els = root.querySelectorAll('.fps');
      for (var j = 0; j < els.length; j++) {
        var s = by[els[j].getAttribute('data-s')];
        els[j].textContent = s ? (s.error && !s.fps ? 'no picture' : s.fps + ' fps') : '';
      }
    });
  }

  var api = {
    open: function () {
      build();
      if (window.qhSaver) window.qhSaver(false);
      getJson('/api/qh/cams', function (r) {
        cams = (r && r.cameras) || [];
        if (!cams.length) return;
        sel = Math.min(sel, cams.length - 1);
        mode = 'grid';
        lastKey = Date.now();
        root.className = 'on';
        renderGrid();
        if (statTimer) clearInterval(statTimer);
        statTimer = setInterval(stats, 2000);
      });
    },
    close: function () {
      if (!root || mode === 'closed') return;
      stopAll();
      grid.innerHTML = ''; full.innerHTML = ''; full.className = 'full';
      root.className = '';
      mode = 'closed';
      if (statTimer) { clearInterval(statTimer); statTimer = null; }
      if (window.qhSaver && window.qhSaver.pending && window.qhSaver.pending()) window.qhSaver(true);
    },
    isOpen: function () { return mode !== 'closed'; }
  };
  window.qhCams = api;

  var lastKey = 0;
  // a camera page nobody touches for 15 minutes closes itself
  setInterval(function () { if (mode !== 'closed' && Date.now() - lastKey > 15 * 60000) api.close(); }, 30000);

  window.addEventListener('keydown', function (e) {
    if (mode === 'closed') return;
    lastKey = Date.now();
    try { QuietHome.postMessage('key'); } catch (err) {}   // keeps Quiet Home's idle timer awake
    var k = e.keyCode;
    var back = k === 10009 || k === 27 || k === 8 || k === 461;
    if (mode === 'grid') {
      if (back) api.close();
      else if (k === 37 && sel % 2 === 1) { sel--; markSel(); }
      else if (k === 39 && sel % 2 === 0 && sel + 1 < cams.length) { sel++; markSel(); }
      else if (k === 38 && sel >= 2) { sel -= 2; markSel(); }
      else if (k === 40 && sel + 2 < cams.length) { sel += 2; markSel(); }
      else if (k === 13) openFull();
    } else if (mode === 'full') {
      if (back) backToGrid();
      else if ((k === 37 || k === 39) && cams[sel] && cams[sel].full2) { lens = lens ? 0 : 1; stopAll(); showLens(); }
    }
    e.preventDefault();
    e.stopImmediatePropagation();
  }, true);

  // leaving the home screen (Fire TV, an app) ends the streams
  document.addEventListener('visibilitychange', function () { if (document.hidden) api.close(); });
})();
