/*
 * Quiet Home screen saver for the Glasshouse Home page (Samsung Tizen port).
 * Quiet Home calls qhSaver(true) after the idle time and qhSaver(false) on a key.
 * Shows a large clock, the date, the weather and up to five Home Assistant values
 * on black, in Glasshouse's type (Outfit / Manrope). The block drifts a little every
 * minute against burn-in and is dimmer at night. The first key only ends the saver.
 */
(function () {
  var on = false, root = null, block = null, timer = null, dataTimer = null, lastData = 0;
  var DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
  var MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August',
    'September', 'October', 'November', 'December'];
  var ICONS = {
    thermometer: '<path d="M14 14.8V5a2 2 0 0 0-4 0v9.8a4 4 0 1 0 4 0z"/>',
    flash: '<path d="M13 3 5 14h6l-1 7 8-11h-6l1-7z"/>',
    home: '<path d="M3 11.5 12 4l9 7.5"/><path d="M5.5 9.8V20h13V9.8"/>',
    battery: '<rect x="3" y="7" width="16" height="10" rx="2"/><path d="M21 11v2"/>',
    cloud: '<path d="M7 18.5h10.5a4 4 0 0 0 .4-7.98A6 6 0 0 0 6.3 11a3.75 3.75 0 0 0 .7 7.5z"/>',
    dot: '<circle cx="12" cy="12" r="3"/>'
  };
  function svg(name) {
    return '<svg viewBox="0 0 24 24" width="34" height="34" fill="none" stroke="currentColor" stroke-width="1.6" ' +
      'stroke-linecap="round" stroke-linejoin="round">' + (ICONS[name] || ICONS.dot) + '</svg>';
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }
  function pad(n) { return (n < 10 ? '0' : '') + n; }

  function build() {
    if (root) return;
    var css = document.createElement('style');
    css.textContent =
      '#qhSaver{position:fixed;left:0;top:0;right:0;bottom:0;background:#000;z-index:2147483000;opacity:0;' +
      'transition:opacity 1.2s ease;pointer-events:none;color:#ece7df;font-family:Manrope,sans-serif}' +
      '#qhSaver.on{opacity:1}' +
      '#qhSaver .bg{position:absolute;left:-3%;top:-3%;right:-3%;bottom:-3%;background-size:cover;background-position:center;' +
      'opacity:0;transition:opacity 2s ease}' +
      '#qhSaver .shade{position:absolute;left:0;top:0;right:0;bottom:0;background:radial-gradient(ellipse at center, rgba(0,0,0,.25) 0%, rgba(0,0,0,.7) 100%)}' +
      '#qhSaver .blk{position:absolute;left:50%;top:50%;transform:translate(-50%,-50%);text-align:center;' +
      'transition:opacity .8s ease;white-space:nowrap}' +
      '#qhSaver .time{font-family:Outfit,sans-serif;font-weight:300;font-size:230px;line-height:1;letter-spacing:-4px;color:#e8c04a}' +
      '#qhSaver .time i{font-style:normal;opacity:.55;padding:0 4px}' +
      '#qhSaver .date{font-size:42px;margin-top:18px;opacity:.85;color:#e8c04a}' +
      '#qhSaver .music{display:flex;align-items:center;justify-content:center;gap:14px;font-size:30px;margin-top:14px;color:#ece7df;opacity:.75;max-width:1500px;overflow:hidden;text-overflow:ellipsis}' +
      '#qhSaver .music:empty{display:none}' +
      '#qhSaver .music svg{flex:none;color:#e8c04a}' +
      '#qhSaver .wx{font-size:30px;margin-top:10px;opacity:.55}' +
      '#qhSaver .vals{display:flex;justify-content:center;margin-top:64px}' +
      '#qhSaver .val{padding:0 40px;border-left:1px solid rgba(255,255,255,.18)}' +
      '#qhSaver .val:first-child{border-left:0}' +
      '#qhSaver .v{display:flex;align-items:center;justify-content:center;font-size:48px;font-family:Outfit,sans-serif;font-weight:400;color:#e8c04a}' +
      '#qhSaver .v svg{margin-right:12px;opacity:.75}' +
      '#qhSaver .l{font-size:26px;opacity:.55;margin-top:8px}' +
      '#qhSaver .extra{display:flex;justify-content:center;gap:42px;margin-top:46px;font-size:28px;opacity:.6}' +
      '#qhSaver .extra span{display:flex;align-items:center;gap:10px}';
    document.head.appendChild(css);
    root = document.createElement('div');
    root.id = 'qhSaver';
    root.innerHTML = '<div class="bg"></div><div class="bg"></div><div class="shade"></div><div class="blk"><div class="time"></div><div class="date"></div><div class="music"></div><div class="wx"></div><div class="vals"></div><div class="extra"></div></div>';
    document.body.appendChild(root);
    block = root.querySelector('.blk');
  }

  // The same time-of-day picture Glasshouse Home uses, darker, slowly drifting.
  var bgSlot = '', bgFlip = false;
  function slotOf(h) { return h < 6 ? 'night' : h < 11 ? 'morning' : h < 17 ? 'afternoon' : h < 21 ? 'evening' : 'night'; }
  // Photos uploaded on the phone page replace the time-of-day picture: a new one every minute.
  var photos = [], photosAt = 0, photoIx = -1;
  function loadPhotos() {
    photosAt = Date.now();
    fetch('/api/home/photos').then(function (r) { return r.json(); }).then(function (j) { photos = (j && j.photos) || []; }).catch(function () {});
  }
  // Two layers: the next picture is fully loaded and decoded off-screen first, then cross-faded in.
  // Swapping backgroundImage directly showed a half-black, half-drawn picture for a moment.
  var bgIx = 0, bgUrl = '', bgLoading = false;
  function showBg(url, op) {
    var layers = root.querySelectorAll('.bg'), cur = layers[bgIx];
    if (url === bgUrl) { cur.style.opacity = op; return; }
    if (bgLoading) return;
    bgLoading = true;
    var img = new Image();
    img.onload = function () {
      bgLoading = false; bgUrl = url;
      var next = layers[1 - bgIx];
      next.style.backgroundImage = 'url(' + url + ')';
      // one frame later, so the layer is painted before it fades in
      setTimeout(function () { next.style.opacity = op; cur.style.opacity = '0'; bgIx = 1 - bgIx; }, 60);
    };
    img.onerror = function () { bgLoading = false; };
    img.src = url;
  }
  function updateBg(d, night) {
    var slot = slotOf(d.getHours());
    if (Date.now() - photosAt > 600000) loadPhotos();
    if (photos.length) {
      photoIx = (photoIx + 1) % photos.length; bgSlot = '';
      showBg('/api/home/photo?f=' + encodeURIComponent(photos[photoIx]), night ? '0.34' : '0.62');
    } else {
      bgSlot = slot;
      showBg('/api/home/wallpaper?slot=' + slot + '&v=saver', night ? '0.28' : '0.42');
    }
    bgFlip = !bgFlip;
    // no slow zoom: a full-screen transform animation kept the TV's web renderer at ~85 % CPU the whole time
  }
  function tick() {
    var d = new Date();
    root.querySelector('.time').innerHTML = pad(d.getHours()) + '<i>:</i>' + pad(d.getMinutes());
    root.querySelector('.date').textContent = DAYS[d.getDay()] + ' ' + d.getDate() + ' ' + MONTHS[d.getMonth()];
    var h = d.getHours(), night = h >= 22 || h < 6;
    var bop = night ? '0.5' : '1';
    updateBg(d, night);
    // a small drift every 10 minutes against burn-in: fade out, move, fade in (no visible jump)
    if (d.getMinutes() % 10 === 0 || !block.style.marginLeft) {
      block.style.opacity = '0';
      setTimeout(function () {
        block.style.marginLeft = Math.round((Math.random() * 2 - 1) * 120) + 'px';
        block.style.marginTop = Math.round((Math.random() * 2 - 1) * 70) + 'px';
        block.style.opacity = bop;
      }, 900);
    } else block.style.opacity = bop;
    if (Date.now() - lastData > 55000) loadData();
  }

  function getJson(url, cb) {
    try {
      var x = new XMLHttpRequest();
      x.open('GET', url + (url.indexOf('?') < 0 ? '?' : '&') + 't=' + Date.now(), true);
      x.timeout = 8000;
      x.onload = function () { try { cb(JSON.parse(x.responseText)); } catch (e) { cb(null); } };
      x.onerror = x.ontimeout = function () { cb(null); };
      x.send();
    } catch (e) { cb(null); }
  }

  var WX = { 'clear-night': 'Clear night', cloudy: 'Cloudy', fog: 'Fog', hail: 'Hail', lightning: 'Thunder',
    'lightning-rainy': 'Thunderstorm', partlycloudy: 'Partly cloudy', pouring: 'Heavy rain', rainy: 'Rain',
    snowy: 'Snow', 'snowy-rainy': 'Sleet', sunny: 'Sunny', windy: 'Windy', 'windy-variant': 'Windy' };

  function loadData() {
    lastData = Date.now();
    getJson('/api/home/weather', function (w) {
      var el = root.querySelector('.wx');
      if (w && w.ok && typeof w.temp === 'number') {
        el.textContent = Math.round(w.temp) + '°  ·  ' + (WX[w.condition] || w.condition || '') + (w.city ? '  ·  ' + w.city : '');
      } else el.textContent = '';
    });
    // values and extra lines switched off on the phone page stay hidden
    getJson('/api/qh/saverhide', function (h) {
      hide = h || { vals: [], extra: [] };
      loadValues();
    });
  }

  var hide = { vals: [], extra: [] };
  function loadValues() {
    getJson('/api/home/info', function (r) {
      var lines = (r && r.ok && r.lines) || [], html = '', n = 0;
      for (var i = 0; i < lines.length && n < 5; i++) {
        var l = lines[i];
        if (!l.v || (hide.vals || []).indexOf(l.entity) >= 0) continue;
        n++;
        var unit = l.unit || '';
        var val = esc(l.v) + (unit ? (/^[°%]/.test(unit) ? '' : ' ') + esc(unit) : '');
        html += '<div class="val"><div class="v">' + svg(l.icon) + val + '</div><div class="l">' + esc(l.label) + '</div></div>';
      }
      root.querySelector('.vals').innerHTML = html;
    });
    getJson('/api/qh/saverextra', function (r) {
      var items = (r && r.ok && r.items) || [], html = '';
      for (var i = 0; i < items.length && i < 5; i++) {
        if ((hide.extra || []).indexOf(i) >= 0) continue;
        html += '<span>' + (window.qhIcon ? window.qhIcon(items[i].icon, 30) : '') + esc(items[i].text) + '</span>';
      }
      root.querySelector('.extra').innerHTML = html;
    });
  }

  // what is playing right now (the music line of the dashboard data), under the date; empty when nothing plays
  var musicTimer = null;
  var NOTE = '<svg width="30" height="30" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M9 18V5l10-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="16" cy="16" r="3"/></svg>';
  function loadMusic() {
    getJson('/api/qh/dash', function (r) {
      if (!root) return;
      var el = root.querySelector('.music'), now = (r && r.ok && r.data && r.data.now) || [], t = '';
      for (var i = 0; i < now.length; i++) if (now[i] && now[i].icon === 'music' && now[i].text) { t = now[i].text; break; }
      if (!t) { el.innerHTML = ''; return; }
      var sp = document.createElement('span'); sp.textContent = t;
      el.innerHTML = NOTE; el.appendChild(sp);
    });
  }

  var pendingShow = false;
  window.qhSaver = function (show) {
    // cameras open: wait; if the camera page later closes by itself (no key for 15 min), show the saver then
    if (show && window.qhCams && window.qhCams.isOpen()) { pendingShow = true; return; }
    pendingShow = false;
    build();
    if (show === on) return;
    on = !!show;
    if (on) {
      lastData = 0;
      tick();
      root.classList.add('on');
      timer = setInterval(tick, 60000);
      loadMusic(); musicTimer = setInterval(loadMusic, 20000);
      // the clock changes on the minute: one quick catch-up after the first tick
      setTimeout(function () { if (on) tick(); }, (60 - new Date().getSeconds()) * 1000 + 200);
    } else {
      root.classList.remove('on');
      if (timer) { clearInterval(timer); timer = null; }
      if (musicTimer) { clearInterval(musicTimer); musicTimer = null; }
    }
  };

  window.qhSaver.pending = function () { return pendingShow; };

  // The key that ends the saver does nothing else on the page.
  window.addEventListener('keydown', function (e) {
    if (!on) return;
    window.qhSaver(false);
    e.preventDefault();
    e.stopImmediatePropagation();
  }, true);
})();
