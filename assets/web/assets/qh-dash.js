/*
 * Quiet Home TV dashboard, layout "E": wallpaper, big clock and weather, a "now" line that only
 * shows what is going on, three info cards (energy, orders, fuel) and a dock of four buttons.
 * Only the dock buttons take focus; the cards are for reading.
 * Data: /api/qh/dash (Jinja template rendered by Home Assistant, see dash_template in
 * quiet-home-ha.json; "hist" = 30 daily fuel prices from HA's statistics, see fuel_history).
 * Labels come from the data too: currency, energy.cycle, orders.shops, fuel.title/name/unit/vehicle.
 * Dock: Fire TV, Cameras, TV Mode (script.tv_mode_toggle: TV spots on, rest off / lights back), Apps.
 * Remote: Left/Right move along the dock, OK acts, Back closes a panel.
 */
(function () {
  var root, tvBusyUntil = 0, tvWant = null, tvWantUntil = 0, data = null, hist = [], lastOk = 0, focusIdx = 0, panel = null, panelEl = null, apps = [], toastTimer = null, camCount = null;
  var DOCK = ['firetv', 'cams', 'tvmode', 'apps'];
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }
  function ic(n, s) { return window.qhIcon ? window.qhIcon(n, s || 26) : ''; }
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  function num(v, d) { return typeof v === 'number' ? v.toFixed(d) : '–'; }
  function money(v) { return typeof v === 'number' ? String(Math.round(v)).replace(/\B(?=(\d{3})+(?!\d))/g, ',') : '–'; }
  var OC = { ordered: '#A78BFA', onway: '#22D3EE', delivery: '#FACC15', delivered: '#4ADE80', failed: '#F87171' };
  var SHOPC = ['#22D3EE', '#FB923C', '#F87171', '#A78BFA', '#4ADE80'];
  var STORD = { failed: 0, delivery: 1, delivered: 2 };
  var DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
  var MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
  var SVG_TV = '<svg width="56" height="56" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="5" width="19" height="12" rx="2"/><path d="M8 21h8M12 17v4"/></svg>';
  var SVG_CAM = '<svg width="56" height="56" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round"><rect x="3" y="7" width="13" height="10" rx="2"/><path d="M16 11l5-3v8l-5-3z"/></svg>';
  var SVG_APPS = '<svg width="56" height="56" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><rect x="4" y="4" width="6" height="6" rx="1.5"/><rect x="14" y="4" width="6" height="6" rx="1.5"/><rect x="4" y="14" width="6" height="6" rx="1.5"/><rect x="14" y="14" width="6" height="6" rx="1.5"/></svg>';

  function req(method, url, body, cb) {
    var x = new XMLHttpRequest();
    x.open(method, url, true);
    x.timeout = 10000;
    if (body) x.setRequestHeader('Content-Type', 'application/json');
    x.onload = function () { var r = null; try { r = JSON.parse(x.responseText); } catch (e) {} if (cb) cb(r); };
    x.onerror = x.ontimeout = function () { if (cb) cb(null); };
    x.send(body ? JSON.stringify(body) : null);
  }

  var CSS =
    '#qhDash{position:fixed;left:0;top:0;right:0;bottom:0;z-index:2147480000;background:#111;color:#eceae4;font-family:Manrope,sans-serif;overflow:hidden}' +
    '#qhDash,#qhDash *{box-sizing:border-box}' +
    '#qhDash .bg{position:absolute;left:0;top:0;right:0;bottom:0;background:#111 center/cover no-repeat}' +
    '#qhDash .sh{position:absolute;left:0;top:0;right:0;bottom:0;background:linear-gradient(180deg,rgba(0,0,0,.45),rgba(0,0,0,.3) 30%,rgba(0,0,0,.8) 52%,rgba(0,0,0,.9))}' +
    '#qhDash .gold{color:#e8c04a}#qhDash .muted{color:#a09d95}#qhDash .green{color:#5fd38d}#qhDash .red{color:#ff7a6e}' +
    '#qhDash .clock{position:absolute;left:90px;top:60px;font:300 180px Outfit,sans-serif;line-height:1;letter-spacing:-3px}' +
    '#qhDash .date{position:absolute;left:96px;top:250px;font-size:34px}' +
    '#qhDash .wx{position:absolute;right:90px;top:70px;text-align:right;max-width:980px}' +
    '#qhDash .wx .t{font:300 120px Outfit,sans-serif;line-height:1}#qhDash .wx .c{font-size:30px;margin-top:4px}' +
    '#qhDash .wx .s{font-size:24px;color:#d6d1c6;margin-top:6px}#qhDash .wx .off{display:inline-block;color:#ff8a7e;font-size:21px;margin-top:10px;background:rgba(20,20,20,.75);border:1.5px solid rgba(255,122,110,.7);border-radius:30px;padding:6px 18px}' +
    '#qhDash .now{position:absolute;left:90px;right:90px;top:322px;height:56px;display:flex;gap:16px;overflow:hidden}' +
    '#qhDash .chip{background:rgba(20,20,20,.62);border:1.5px solid rgba(232,192,74,.6);border-radius:40px;padding:10px 22px;font-size:25px;display:flex;gap:10px;align-items:center;white-space:nowrap;flex:0 0 auto}' +
    '#qhDash .now.sm .chip{font-size:21px;padding:8px 16px;gap:8px}#qhDash .now.sm{gap:12px}' +
    '#qhDash .now.xs .chip{font-size:18px;padding:8px 12px;gap:6px}#qhDash .now.xs{gap:8px}' +
    '#qhDash .chip.warn{border-color:rgba(255,122,110,.75)}' +
    '#qhDash .info{position:absolute;left:90px;right:90px;top:405px;height:380px;display:grid;grid-template-columns:1fr 1.15fr 1fr;gap:26px}' +
    '#qhDash.calm .info{top:345px;height:440px}' +
    '#qhDash .card{background:rgba(24,24,23,.8);border-radius:24px;padding:24px 28px;border:1px solid rgba(232,192,74,.25);display:flex;flex-direction:column;min-width:0;overflow:hidden}' +
    '#qhDash .card h3{margin:0 0 12px;font-size:22px;letter-spacing:.08em;color:#e8c04a;font-weight:800;display:flex;justify-content:space-between;gap:12px}' +
    '#qhDash .card h3 span{color:#b9b4aa;letter-spacing:0;font-weight:400;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}' +
    '#qhDash .v{font:400 64px Outfit,sans-serif;line-height:1}#qhDash .u{font-size:28px;color:#d6d1c6}' +
    '#qhDash .r{display:flex;justify-content:space-between;gap:12px;font-size:23px;margin-top:10px;color:#d6d1c6;white-space:nowrap}' +
    '#qhDash .bar{height:12px;border-radius:6px;background:#3a3a36;margin-top:16px;overflow:hidden}#qhDash .bar i{display:block;height:100%;border-radius:6px;background:linear-gradient(90deg,#d4af37,#f3d36b)}' +
    '#qhDash .seg{display:grid;grid-template-columns:repeat(4,1fr);gap:8px;margin-top:6px}#qhDash .seg i{height:10px;border-radius:5px;display:block}' +
    '#qhDash .cnt{display:grid;grid-template-columns:repeat(4,1fr);text-align:center;margin-top:8px}#qhDash .cnt b{display:block;font:400 42px Outfit,sans-serif}#qhDash .cnt span{font-size:17px;color:#b9b4aa;white-space:nowrap}' +
    '#qhDash .it{display:flex;justify-content:space-between;gap:14px;font-size:22px;border:1px solid rgba(232,192,74,.35);border-radius:12px;padding:8px 14px;margin-top:10px;min-width:0}' +
    '#qhDash .it b{font-weight:400;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0}' +
    '#qhDash .it span{color:#e8c04a;font-size:18px;font-weight:700;white-space:nowrap;flex:0 0 auto}' +
    '#qhDash .seg i.off{background:transparent;border:1.5px dashed rgba(255,255,255,.22);height:10px}' +
    '#qhDash .cnt .zero{opacity:.45}#qhDash .cnt em{display:inline-block;width:10px;height:10px;border-radius:5px;margin-right:6px;vertical-align:1px}' +
    '#qhDash .shp{border:1.5px solid;border-radius:20px;padding:2px 14px;font-size:19px;font-weight:700}' +
    '#qhDash .spark{margin-top:14px;display:block}' +
    '#qhDash .dock{position:absolute;left:90px;right:90px;bottom:56px;display:flex;gap:24px}' +
    '#qhDash .b{flex:1;height:150px;border-radius:26px;background:rgba(30,30,28,.88);display:flex;flex-direction:column;justify-content:center;align-items:center;gap:8px;font-size:29px;font-weight:700;' +
    'border:1.5px solid rgba(255,255,255,.12);transition:transform .12s ease;min-width:0}' +
    '#qhDash .b .s{font-size:20px;font-weight:400;color:#b9b4aa;white-space:nowrap;max-width:92%;overflow:hidden;text-overflow:ellipsis}#qhDash .b svg{color:#e8c04a}' +
    '#qhDash .b.armed{border-color:rgba(255,122,110,.8)}#qhDash .b.armed .s{color:#ff8a7e}#qhDash .b.lit .s{color:#e8c04a}' +
    '#qhDash .b.on{box-shadow:0 0 0 5px #fff,0 0 40px 6px rgba(255,255,255,.25);transform:scale(1.04)}' +
    '#qhDash .ov{position:absolute;left:0;top:0;right:0;bottom:0;background:rgba(10,10,10,.94);display:none;padding:56px 72px}' +
    '#qhDash .ov.on{display:block}#qhDash .ov h3{margin:0 0 22px;font:600 36px Manrope,sans-serif}' +
    '#qhDash .ov h4{margin:30px 0 16px;font:600 24px Manrope,sans-serif;color:#a09d95;letter-spacing:.06em}' +
    '#qhDash .ov .grid{display:grid;grid-template-columns:repeat(6,1fr);gap:22px}#qhDash .ov .grid.sc{grid-template-columns:repeat(3,1fr)}' +
    '#qhDash .ov .pi{border-radius:18px;background:#232322;padding:16px;text-align:center;font-size:21px;font-weight:600;transition:transform .12s ease;min-width:0}' +
    '#qhDash .ov .pi img{width:120px;height:120px;border-radius:24px;display:block;margin:0 auto 10px}' +
    '#qhDash .ov .lt{text-align:left;height:120px;position:relative}#qhDash .ov .lt .s{font-size:17px;color:#a09d95;margin-top:4px;font-weight:400}' +
    '#qhDash .ov .lt.lit{background:#3a3220;box-shadow:inset 0 0 0 2px rgba(232,192,74,.7)}#qhDash .ov .lt.na{opacity:.45}' +
    '#qhDash .ov .scn{text-align:left;height:110px;background:linear-gradient(160deg,#2a2618,#1f1d18)}#qhDash .ov .scn .s{font-size:18px;color:#a09d95;margin-top:6px;font-weight:400}' +
    '#qhDash .ov .pi.sel{box-shadow:0 0 0 4px #fff;transform:scale(1.04)}' +
    '#qhDash .toast{position:absolute;left:50%;bottom:230px;transform:translateX(-50%);background:#2a2618;border:1.5px solid rgba(232,192,74,.7);' +
    'border-radius:16px;padding:14px 26px;font-size:24px;display:none;white-space:nowrap}#qhDash .toast.on{display:block}';

  function build() {
    if (root) return;
    var st = document.createElement('style'); st.textContent = CSS; document.head.appendChild(st);
    root = document.createElement('div'); root.id = 'qhDash';
    root.innerHTML = '<div class="bg" id="qdBg"></div><div class="sh"></div>' +
      '<div class="clock" id="qdClock"></div><div class="date" id="qdDate"></div><div class="wx" id="qdWx"></div>' +
      '<div class="now" id="qdNow"></div><div class="info" id="qdInfo"></div><div class="dock" id="qdDock"></div>' +
      '<div class="ov" id="qdOv"></div><div class="toast" id="qdToast"></div>';
    document.body.appendChild(root);
    tick();
    render();
  }

  var bgSlot = '';
  function slotOf(h) { return h < 6 ? 'night' : h < 11 ? 'morning' : h < 17 ? 'afternoon' : h < 21 ? 'evening' : 'night'; }
  function tick() {
    if (!root) return;
    var n = new Date();
    document.getElementById('qdClock').textContent = pad(n.getHours()) + ':' + pad(n.getMinutes());
    document.getElementById('qdDate').textContent = DAYS[n.getDay()] + ' ' + n.getDate() + ' ' + MONTHS[n.getMonth()];
    var slot = slotOf(n.getHours());
    // the server picks the picture (time of day, own photo, photo rotation or none); ask again every minute
    var key = slot + '|' + Math.floor(n.getTime() / 60000);
    if (key !== bgSlot) { bgSlot = key; document.getElementById('qdBg').style.backgroundImage = 'url(/api/home/wallpaper?slot=' + slot + '&v=dash&t=' + key.split('|')[1] + ')'; }
  }

  function weather(d) {
    var a = [], s = [];
    if (d.indoor != null) a.push('Inside ' + Math.round(d.indoor) + '°');
    if (d.hum_in != null) a.push('Humidity ' + esc(d.hum_in) + ' %');
    if (typeof d.co2 === 'number' && d.co2 >= 0) a.push('<span' + (d.co2 > 1000 ? ' class="red"' : '') + '>CO2 ' + d.co2 + ' ppm</span>');
    if (typeof d.pm25 === 'number' && d.pm25 >= 0) a.push('<span' + (d.pm25 > 35 ? ' class="red"' : '') + '>PM2.5 ' + d.pm25 + '</span>');
    if (d.sunset) s.push('Sunset ' + esc(d.sunset));
    if (d.rain != null && d.rain !== '') s.push('Rain ' + esc(d.rain) + ' %');
    if (d.tide) s.push('High tide ' + esc(String(d.tide).split(' ')[0]));
    if (d.extra) s.push(esc(d.extra));
    var stale = lastOk && Date.now() - lastOk > 120000, t = new Date(lastOk);
    return '<div class="t gold">' + Math.round(d.temp || 0) + '°</div>' +
      '<div class="c">' + (d.cond ? esc(d.cond) + ' · ' : '') + 'feels ' + Math.round(d.feels || 0) + '°</div>' +
      (a.length ? '<div class="s">' + a.join(' · ') + '</div>' : '') + '<div class="s">' + s.join(' · ') + '</div>' +
      (stale ? '<div class="off">Home Assistant not reachable · data from ' + pad(t.getHours()) + ':' + pad(t.getMinutes()) + '</div>' : '');
  }

  function nowLine(d) {
    var h = '', L = d.now || [];
    for (var i = 0; i < L.length; i++) h += '<div class="chip' + (L[i].warn ? ' warn' : '') + '">' + ic(L[i].icon, 28) + esc(L[i].text) + '</div>';
    return h;
  }

  function spark(vals) {
    if (!vals || vals.length < 2) return '';
    var mn = Math.min.apply(null, vals), mx = Math.max.apply(null, vals), rng = mx - mn, pts = [];
    for (var i = 0; i < vals.length; i++) {
      var x = Math.round(i * 300 / (vals.length - 1)), y = rng > 0 ? Math.round(8 + (mx - vals[i]) / rng * 62) : 40;
      pts.push(x + ',' + y);
    }
    return '<svg class="spark" viewBox="0 0 300 90" width="100%" height="110"><polyline fill="none" stroke="#e8c04a" stroke-width="3" stroke-linejoin="round" points="' + pts.join(' ') + '"/>' +
      '<text x="0" y="88" fill="#9a978f" font-size="14">' + vals.length + ' days</text>' +
      '<text x="300" y="88" fill="#9a978f" font-size="14" text-anchor="end">min ' + mn.toFixed(2) + ' · max ' + mx.toFixed(2) + '</text></svg>';
  }

  function cards(d) {
    var e = d.energy || {}, o = d.orders || {}, f = d.fuel || {};
    var items = '';
    var T = (o.today || []).slice().sort(function (a, b) { return (STORD[a.st] || 0) - (STORD[b.st] || 0); }), more = Math.max(0, T.length - 2) + (o.more || 0);
    for (var i = 0; i < T.length && i < 2; i++) {
      var tc = OC[T[i].st] || OC.delivery;
      items += '<div class="it" style="border-color:' + tc + '88;background:' + tc + '14"><b>' + esc(T[i].name) + '</b><span style="color:' + tc + '">' +
        esc(String(T[i].shop).toUpperCase()) + ' · ' + esc(String(T[i].state).toUpperCase()) + '</span></div>';
    }
    var yd = typeof f.today === 'number' && typeof f.yesterday === 'number' ? f.today - f.yesterday : 0;
    var td = typeof f.today === 'number' && typeof f.tomorrow === 'number' ? f.tomorrow - f.today : 0;
    var ydTxt = yd < -0.004 ? '<span class="green">' + yd.toFixed(2) + ' since yesterday</span>' : (yd > 0.004 ? '<span class="red">+' + yd.toFixed(2) + ' since yesterday</span>' : '<span>Unchanged today</span>');
    var tdTxt = '<span class="' + (td > 0.004 ? 'red' : (td < -0.004 ? 'green' : '')) + '">tomorrow ' + num(f.tomorrow, 2) + '</span>';
    var shops = [], SH = o.shops || [], cur = d.currency ? ' ' + esc(d.currency) : '';
    for (var q = 0; q < SH.length && q < 4; q++) {
      var sc = SH[q].color || SHOPC[q % SHOPC.length];
      if (SH[q].n) shops.push('<span class="shp" style="color:' + sc + ';border-color:' + sc + '77;background:' + sc + '1a">' + esc(SH[q].name) + ' ' + esc(SH[q].n) + '</span>');
    }
    function seg(c, n) { return n ? '<i style="background:' + c + '"></i>' : '<i class="off"></i>'; }
    function cnt(c, n, label) {
      return '<div' + (n ? '' : ' class="zero"') + '><b>' + esc(n) + '</b><span><em style="background:' + c + '"></em>' + label + '</span></div>';
    }
    return '<div class="card"><h3>ENERGY<span>' + esc(e.cycle || 'Billing cycle') + ' · ' + esc(e.days) + ' days left</span></h3>' +
      '<div class="v">' + esc(e.w) + '<span class="u"> W now</span></div>' +
      '<div class="bar"><i style="width:' + Math.max(0, Math.min(100, e.pct || 0)) + '%"></i></div>' +
      '<div class="r"><span>' + esc(e.kwh) + ' kWh used</span><span>' + esc(e.pct) + ' % of forecast</span></div>' +
      '<div class="r" style="margin-top:18px"><span>Bill so far</span><b class="green">' + money(e.bill) + cur + '</b></div>' +
      '<div class="r"><span>Projected</span><b class="gold">' + money(e.proj) + cur + '</b></div>' +
      '<div class="r"><span>vs last cycle</span><b class="' + (e.vs <= 0 ? 'green' : 'red') + '">' + (e.vs <= 0 ? '↓ ' : '↑ ') + Math.abs(e.vs || 0) + ' %</b></div></div>' +
      '<div class="card"><h3>ORDERS<span>' + esc(o.open) + ' open</span></h3>' +
      '<div class="seg">' + seg(OC.ordered, o.ordered) + seg(OC.onway, o.onway) + seg(OC.delivery, o.delivery) + seg(OC.delivered, o.delivered) + '</div>' +
      '<div class="cnt">' + cnt(OC.ordered, o.ordered, 'Ordered') + cnt(OC.onway, o.onway, 'On the way') + cnt(OC.delivery, o.delivery, 'Delivery') + cnt(OC.delivered, o.delivered, 'Delivered today') + '</div>' +
      (items || '<div class="r" style="margin-top:18px"><span class="muted">Nothing arriving today</span></div>') +
      '<div class="r" style="margin-top:auto;padding-top:10px;align-items:center"><span style="display:flex;gap:10px">' + shops.join('') + '</span>' + (more ? '<span class="gold">+' + more + ' more today</span>' : '') + '</div></div>' +
      '<div class="card"><h3>' + esc(f.title || 'FUEL') + '<span>' + esc(f.name || '') + '</span></h3>' +
      '<div class="v gold">' + num(f.today, 2) + '<span class="u"> ' + esc(f.unit || (d.currency ? d.currency + '/L' : '/L')) + '</span></div>' +
      '<div class="r">' + ydTxt + tdTxt + '</div>' + spark(hist) +
      (f.tank != null ? '<div class="r" style="margin-top:auto"><span>' + esc(f.vehicle || 'Tank') + ' ' + esc(f.tank) + ' %' + (f.fill_l != null ? ' · ' + esc(f.fill_l) + ' L to fill' : '') + '</span>' +
        (typeof f.fill_cost === 'number' ? '<b class="gold">Fill up ≈ ' + money(f.fill_cost) + cur + '</b>' : '') + '</div>' : '') +
      '</div>';
  }

  function dock(d) {
    var tv = !!d.tvmode, busy = Date.now() < tvBusyUntil;
    var B = {
      firetv: '<div class="b" data-act="firetv">' + SVG_TV + 'Fire TV<span class="s">watch</span></div>',
      cams: '<div class="b" data-act="cams">' + SVG_CAM + 'Cameras<span class="s">' + (d.cams ? esc(d.cams) : camCount == null ? '' : camCount ? camCount + ' camera' + (camCount === 1 ? '' : 's') : 'none set up') + '</span></div>',
      tvmode: '<div class="b' + (tv ? ' lit' : '') + '" data-act="tvmode">' + ic('sun', 56) + 'TV Mode<span class="s">' + (busy ? 'switching…' : (tv ? 'on · OK to restore lights' : 'off · OK for TV light')) + '</span></div>',
      apps: '<div class="b" data-act="apps">' + SVG_APPS + 'Apps<span class="s">TV apps</span></div>'
    };
    var h = '';
    for (var i = 0; i < DOCK.length; i++) h += B[DOCK[i]];
    return h;
  }

  function render() {
    if (!root) return;
    var d = data || {};
    if (data) {
      document.getElementById('qdWx').innerHTML = weather(d);
      var nowEl = document.getElementById('qdNow'), line = nowLine(d);
      nowEl.innerHTML = line; nowEl.style.display = line ? '' : 'none';
      // chips that do not fit on the line are dropped whole (most important ones come first)
      // too many events for one line: make the chips smaller first, drop the last ones only as a last resort
      var lim = nowEl.getBoundingClientRect().right, ch = nowEl.querySelectorAll('.chip'), sizes = ['', 'sm', 'xs'];
      for (var z = 0; z < sizes.length; z++) {
        nowEl.className = 'now ' + sizes[z];
        if (!ch.length || ch[ch.length - 1].getBoundingClientRect().right <= lim + 1) break;
      }
      for (var c = ch.length - 1; c > 0; c--) if (ch[c].getBoundingClientRect().right > lim + 1) nowEl.removeChild(ch[c]);
      root.className = line ? '' : 'calm';
      document.getElementById('qdInfo').innerHTML = cards(d);
    }
    document.getElementById('qdDock').innerHTML = dock(d);
    markDock();
  }

  function markDock() {
    var bs = root.querySelectorAll('#qdDock .b');
    for (var i = 0; i < bs.length; i++) bs[i].className = bs[i].className.replace(/ on\b/g, '') + (i === focusIdx ? ' on' : '');
  }

  function toast(t) {
    var el = document.getElementById('qdToast');
    el.textContent = t; el.className = 'toast on';
    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.className = 'toast'; }, 3500);
  }

  function act(id) {
    if (id === 'firetv') { req('POST', '/api/home/open', { kind: 'dev', id: 'hdmi2' }); return; }
    if (id === 'cams') { if (window.qhCams) window.qhCams.open(); return; }
    if (id === 'apps') { openApps(); return; }
    if (id === 'tvmode') {
      if (Date.now() < tvBusyUntil) return;
      tvBusyUntil = Date.now() + 2500; render();
      req('POST', '/api/ha/bar/act', { id: 'script.tv_mode_toggle', action: 'toggle' }, function (r) {
        if (!r || !r.ok) { tvBusyUntil = 0; toast((r && r.error) || 'Home Assistant did not answer'); render(); return; }
        tvWant = !(data && data.tvmode); tvWantUntil = Date.now() + 20000;
        if (data) data.tvmode = tvWant;
        setTimeout(function () { tvBusyUntil = 0; load(); }, 2500);
        render();
      });
    }
  }

  // ---- apps panel: spatial navigation over .pi items
  function openApps() {
    req('GET', '/api/home/catalogue', null, function (c) {
      apps = [];
      var list = (c && c.apps) || [];
      for (var i = 0; i < list.length; i++) if (list[i].icon) apps.push(list[i]);
      panel = 'apps'; panelEl = null;
      var html = '<h3>Apps</h3><div class="grid">';
      for (var j = 0; j < apps.length; j++)
        html += '<div class="pi" data-k="app" data-i="' + j + '"><img src="' + esc(apps[j].icon) + '" alt="">' + esc(apps[j].title) + '</div>';
      html += '</div>';
      var ov = document.getElementById('qdOv'); ov.innerHTML = html; ov.className = 'ov on';
      selPanel(ov.querySelector('.pi'));
    });
  }

  function selPanel(el) {
    if (panelEl) panelEl.className = panelEl.className.replace(/ sel/g, '');
    panelEl = el;
    if (panelEl) panelEl.className += ' sel';
  }

  function movePanel(dir) {
    if (!panelEl) return selPanel(document.querySelector('#qdOv .pi'));
    var a = panelEl.getBoundingClientRect(), ax = a.left + a.width / 2, ay = a.top + a.height / 2, best = null, bestD = 1e9;
    var els = document.querySelectorAll('#qdOv .pi');
    for (var i = 0; i < els.length; i++) {
      var el = els[i]; if (el === panelEl) continue;
      var b = el.getBoundingClientRect(), bx = b.left + b.width / 2, by = b.top + b.height / 2, dx = bx - ax, dy = by - ay, main, side;
      if (dir === 'l') { if (b.right > a.left + 4) continue; main = -dx; side = Math.abs(dy); }
      else if (dir === 'r') { if (b.left < a.right - 4) continue; main = dx; side = Math.abs(dy); }
      else if (dir === 'u') { if (b.bottom > a.top + 4) continue; main = -dy; side = Math.abs(dx); }
      else { if (b.top < a.bottom - 4) continue; main = dy; side = Math.abs(dx); }
      var dist = main + side * (dir === 'l' || dir === 'r' ? 4 : 1);
      if (dist < bestD) { bestD = dist; best = el; }
    }
    if (best) selPanel(best);
  }

  function panelOk() {
    if (!panelEl) return;
    var k = panelEl.getAttribute('data-k'), i = +panelEl.getAttribute('data-i');
    if (k === 'app' && apps[i]) { req('POST', '/api/home/open', { kind: 'app', id: apps[i].id }); closePanel(); return; }
  }

  function closePanel() { panel = null; panelEl = null; var ov = document.getElementById('qdOv'); ov.className = 'ov'; ov.innerHTML = ''; }

  // HA down or template error: keep the last data on screen and say so in the weather corner
  function load() {
    if (camCount == null) req('GET', '/api/qh/cams', null, function (r) { camCount = ((r && r.cameras) || []).length; render(); });
    req('GET', '/api/qh/dash', null, function (r) {
      if (r && r.ok && r.data) { data = r.data; if (tvWant !== null && Date.now() < tvWantUntil && data.tvmode !== tvWant) data.tvmode = tvWant; if (r.hist && r.hist.length) hist = r.hist; lastOk = Date.now() - (typeof r.age === 'number' ? r.age * 1000 : 0); root.style.display = 'block'; }
      render();
    });
  }

  window.qhDash = {
    show: function () { build(); root.style.display = 'block'; load(); },
    hide: function () { if (root) root.style.display = 'none'; },
    _test: function (d, h, ago, k) { build(); root.style.display = 'block'; data = d; hist = h || []; lastOk = Date.now() - (ago || 0); if (k) act(k); render(); }
  };

  window.addEventListener('keydown', function (e) {
    if (!root || root.style.display === 'none') return;
    if (window.qhCams && window.qhCams.isOpen()) return;
    var k = e.keyCode;
    try { QuietHome.postMessage('key'); } catch (err) {}
    if (k === 13 && e.repeat) { e.preventDefault(); e.stopImmediatePropagation(); return; }
    var back = k === 10009 || k === 27 || k === 8 || k === 461;
    if (panel) {
      if (back) closePanel();
      else if (k === 37) movePanel('l'); else if (k === 39) movePanel('r'); else if (k === 38) movePanel('u'); else if (k === 40) movePanel('d');
      else if (k === 13) panelOk();
    }
    else if (k === 37 && focusIdx > 0) { focusIdx--; markDock(); }
    else if (k === 39 && focusIdx < DOCK.length - 1) { focusIdx++; markDock(); }
    else if (k === 13) act(DOCK[focusIdx]);
    e.preventDefault(); e.stopImmediatePropagation();
  }, true);

  setInterval(tick, 5000);
  setInterval(function () { if (root && root.style.display !== 'none' && !document.hidden) load(); }, 20000);
  document.addEventListener('visibilitychange', function () { if (!document.hidden && root) { focusIdx = 0; if (root) markDock(); load(); } });

  // stays hidden (Glasshouse home underneath) until Home Assistant delivers dash_template data
  build(); root.style.display = 'none'; load();
  setTimeout(load, 2500);
})();
