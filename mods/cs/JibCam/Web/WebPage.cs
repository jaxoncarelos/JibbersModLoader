namespace JibCam.Web;

/// <summary>
/// The phone's web page, served by <see cref="Server.WebServer"/>: one self-contained HTML page (its
/// script and styles inline). Kept as C# so the mod is plain source; edit the HTML in place.
/// </summary>
internal static class WebPage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<meta name="theme-color" content="#000000">
<meta name="apple-mobile-web-app-capable" content="yes">
<title>Jib Cam</title>
<style>
  /* The game's own fonts and colours: Barlow Condensed (labels), Inconsolata (the KM/H chip). */
  @font-face { font-family:"Barlow Condensed"; font-weight:800; src:url("/fonts/barlow-xbold.woff2") format("woff2"); font-display:block; }
  @font-face { font-family:"Inconsolata"; font-weight:600; src:url("/fonts/inconsolata.woff2") format("woff2"); font-display:block; }
  :root {
    --ink:#0d0d16; --orange:#ff9a1c; --cream:#fdf5e3; --red:#ff3b30; --glass:rgba(13,13,22,.55);
    --label:"Barlow Condensed","Arial Narrow",sans-serif; --mono:"Inconsolata",ui-monospace,monospace;
    --l:max(14px,env(safe-area-inset-left)); --r:max(14px,env(safe-area-inset-right)); --t:max(12px,env(safe-area-inset-top)); --b:max(14px,env(safe-area-inset-bottom));
  }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; user-select:none; -webkit-user-select:none; -webkit-touch-callout:none; }
  html,body { margin:0; height:100%; background:#000; overflow:hidden; overscroll-behavior:none; touch-action:none; color:#fff; font-family:var(--label); }
  button { font:inherit; color:inherit; border:0; padding:0; background:none; cursor:pointer; }
  #view { position:fixed; inset:0; width:100%; height:100%; display:block; }
  #keep { position:fixed; width:1px; height:1px; opacity:.01; pointer-events:none; left:0; bottom:0; }

  /* Top middle while recording: the time in a red box, as the iPhone camera shows it. */
  #top { position:fixed; top:var(--t); left:0; right:0; display:flex; justify-content:center; pointer-events:none; }
  #rec { display:none; align-items:center; height:32px; padding:0 10px; border-radius:7px;
         background:var(--red); color:#fff; font:600 24px/1 var(--mono); letter-spacing:.02em; }
  body.recording #rec { display:inline-flex; }

  /* The rider and up/down buttons: the zoom presets' look (dark circles in a see-through capsule), white icons. */
  .pill { position:fixed; display:flex; gap:4px; padding:4px; border-radius:999px; background:rgba(0,0,0,.3); }
  .pb { width:40px; height:40px; border-radius:50%; background:rgba(0,0,0,.5); display:grid; place-items:center; transition:transform .1s; }
  .pb:active, .pb.on { transform:scale(.9); }
  .pb svg { width:24px; height:24px; fill:none; stroke:#fff; stroke-width:2.2; stroke-linecap:round; stroke-linejoin:round; }

  /* Shutter: white ring; the red dot becomes a square while recording. */
  .shutter { width:76px; height:76px; border-radius:50%; border:5px solid #fff; box-shadow:0 0 0 2px rgba(0,0,0,.6); position:relative; flex:none; }
  .shutter::after { content:""; position:absolute; inset:7px; border-radius:50%; background:var(--red); transition:all .18s; }
  body.recording .shutter::after { inset:21px; border-radius:6px; }
  .shutter:active { transform:scale(.94); }

  /* Sideways: the shutter on the right. Bottom corners: the rider (left), up and down (right). */
  #rail { position:fixed; display:flex; align-items:center; justify-content:center; }
  #bottom { position:fixed; left:0; right:0; bottom:var(--b); display:flex; justify-content:center; pointer-events:none; }
  #bottom .shutter { pointer-events:auto; }
  #riderPill { left:var(--l); bottom:var(--b); }
  #lift { right:var(--r); bottom:var(--b); }

  /* Zoom, as the iPhone camera does it: presets in a capsule; the one you're in shows the exact zoom. */
  #zoom { position:fixed; display:flex; align-items:center; gap:4px; padding:4px; border-radius:999px; background:rgba(0,0,0,.3); transition:opacity .25s; }
  .zp { width:30px; height:30px; border-radius:50%; background:rgba(0,0,0,.5); color:#fff; font:600 12px/1 var(--mono); display:grid; place-items:center; transition:all .15s; }
  .zp.on { width:40px; height:40px; color:var(--orange); font-size:13px; }
  /* The dial (as the iPhone camera's): a dark disc over the shutter, ticks round its rim, drawn over the whole screen behind the buttons. */
  #dial { position:fixed; left:0; top:0; pointer-events:none; opacity:0; transition:opacity .25s; }
  #dial text { font:600 17px var(--mono); text-anchor:middle; dominant-baseline:central; }
  #dial text.v { fill:var(--orange); font-size:19px; }
  #dial.open { opacity:1; }
  body.dialing #zoom { opacity:0; }

  @media (orientation:portrait) {
    #rail { display:none; }
    #zoom { left:50%; transform:translateX(-50%); bottom:calc(var(--b) + 92px); flex-direction:row; }
    #riderPill, #lift { bottom:calc(var(--b) + 14px); } /* their middles level with the shutter's: (76 - 48) / 2 */
  }
  @media (orientation:landscape) {
    #rail { right:calc(var(--r) + 8px); top:0; bottom:0; flex-direction:column; } /* centred over up/down: (92 - 76) / 2 */
    #bottom { display:none; }
    #zoom { right:calc(var(--r) + 100px); top:50%; transform:translateY(-50%); flex-direction:column-reverse; }
  }

  /* Tap and hold: a ring fills, then the camera jumps there. */
  #hold { position:fixed; width:76px; height:76px; margin:-38px 0 0 -38px; pointer-events:none; display:none; }
  #hold circle { fill:none; stroke-width:5; }
  #hold .track { stroke:rgba(0,0,0,.45); }
  #hold .fill { stroke:var(--orange); stroke-linecap:round; stroke-dasharray:207.4; stroke-dashoffset:207.4; transform:rotate(-90deg); transform-origin:50% 50%; }
  #hold.go .fill { transition:stroke-dashoffset .45s linear; stroke-dashoffset:0; }

  #hint { position:fixed; left:50%; top:50%; transform:translate(-50%,-50%); text-align:center; font:800 22px/1.2 var(--label); font-variant:small-caps;
          letter-spacing:.04em; -webkit-text-stroke:3px #000; paint-order:stroke fill; max-width:80vw; pointer-events:none; }
  #toast { position:fixed; left:50%; top:calc(var(--t) + 44px); transform:translateX(-50%); background:var(--cream); color:var(--ink); font:800 18px/1.15 var(--label);
           font-variant:small-caps; padding:8px 14px; border-radius:8px; border:2.5px solid #000; display:none; max-width:80vw; text-align:center; z-index:4; }
  /* The game isn't the window in front on the PC: it goes quiet there, and so would the clip. */
  #away { position:fixed; left:50%; top:calc(var(--t) + 44px); transform:translateX(-50%); background:var(--cream); color:var(--ink); font:800 16px/1.15 var(--label);
          font-variant:small-caps; padding:7px 12px; border-radius:8px; border:2.5px solid #000; display:none; max-width:80vw; text-align:center; z-index:3; pointer-events:none; }
  body.away #away { display:block; }
  /* Motion not allowed yet (iPhone): asked straight away; the system's prompt needs a press of a button. */
  #motion { position:fixed; inset:0; display:none; align-items:center; justify-content:center; background:rgba(0,0,0,.45); z-index:5; }
  #motion .card { background:var(--cream); color:var(--ink); border:2.5px solid #000; border-radius:12px; padding:16px 20px 18px; max-width:min(80vw,320px);
                  text-align:center; font-variant:small-caps; }
  #motion b { display:block; font:800 26px/1.1 var(--label); letter-spacing:.02em; }
  #motion p { margin:6px 0 14px; font:800 17px/1.2 var(--label); color:#3a3a46; }
  #motion p:empty { margin:0 0 12px; }
  #allow { background:var(--orange); color:var(--ink); border:2.5px solid #000; border-radius:999px; padding:7px 26px; font:800 20px/1 var(--label); font-variant:small-caps; }
</style>
</head>
<body>
<canvas id="view"></canvas>
<svg id="dial" xmlns="http://www.w3.org/2000/svg"></svg>
<video id="keep" muted loop playsinline></video>

<div id="top"><span id="rec">00:00:00</span></div>
<div id="hint"></div>
<div id="toast"></div>
<div id="away">Focus the game to record audio</div>
<div id="motion"><div class="card"><b>Turn on motion</b><p id="motionWhy"></p><button id="allow">Allow</button></div></div>

<div id="rail"><button class="shutter" id="shutterR" aria-label="Record"></button></div>
<div class="pill" id="lift">
  <button class="pb" id="down" aria-label="Down"><svg viewBox="0 0 24 24"><path d="M6 9.5l6 6 6-6"/></svg></button>
  <button class="pb" id="up" aria-label="Up"><svg viewBox="0 0 24 24"><path d="M6 14.5l6-6 6 6"/></svg></button>
</div>
<div id="bottom"><button class="shutter" id="shutterB" aria-label="Record"></button></div>
<!-- Turn to the rider, once: the recenter target. -->
<div class="pill" id="riderPill"><button class="pb" id="rider" aria-label="Turn to the rider">
  <svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="6.5"/><path d="M12 2.5v4M12 17.5v4M2.5 12h4M17.5 12h4"/></svg>
</button></div>
<div id="zoom">
  <button class="zp" data-z="0.5">.5</button><button class="zp on" data-z="1">1×</button><button class="zp" data-z="2">2</button><button class="zp" data-z="5">5</button>
</div>
<svg id="hold" viewBox="0 0 76 76"><circle class="track" cx="38" cy="38" r="33"/><circle class="fill" cx="38" cy="38" r="33"/></svg>

<script>
"use strict";
(() => {
  const $ = id => document.getElementById(id);
  const q = new URLSearchParams(location.search);
  const key = q.get("k") || "";
  const api = path => path + (path.includes("?") ? "&" : "?") + "k=" + encodeURIComponent(key);
  const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const rad = Math.PI / 180;
  const body = document.body;

  // ---------- the picture: one long stream, drawn on a steady clock ----------
  const view = $("view"), ctx = view.getContext("2d");
  let shown = null, lastFrameAt = 0;
  const queue = []; // decoded frames waiting for their time
  let offset = null; // local ms minus the game's ms for a frame: the quickest seen
  const DELAY = 60; // ms of buffer: evens out Wi-Fi jitter
  let picture = { x: 0, y: 0, w: 1, h: 1 }; // where the picture sits on screen (CSS px)
  function draw(bmp) {
    const s = Math.min(view.width / bmp.width, view.height / bmp.height);
    const w = bmp.width * s, h = bmp.height * s, x = (view.width - w) / 2, y = (view.height - h) / 2;
    ctx.fillStyle = "#000"; ctx.fillRect(0, 0, view.width, view.height);
    ctx.drawImage(bmp, x, y, w, h);
    const r = devicePixelRatio || 1;
    picture = { x: x / r, y: y / r, w: w / r, h: h / r };
  }
  function resize() {
    const r = devicePixelRatio || 1;
    view.width = Math.round(innerWidth * r); view.height = Math.round(innerHeight * r);
    if (shown) draw(shown);
  }
  addEventListener("resize", resize);
  resize();
  function present() {
    const now = performance.now();
    let next = null;
    while (queue.length && offset !== null && now - offset - queue[0].ms >= DELAY) {
      if (next) next.bmp.close();
      next = queue.shift();
    }
    while (queue.length > 6) queue.shift().bmp.close(); // far behind: catch up
    if (next) {
      draw(next.bmp);
      if (shown) shown.close();
      shown = next.bmp;
      lastFrameAt = now;
    }
    requestAnimationFrame(present);
  }
  requestAnimationFrame(present);
  async function stream() {
    for (;;) {
      try {
        const r = await fetch(api("/stream"), { cache: "no-store" });
        if (r.status === 403) { hint("Link expired. Scan the code again."); await sleep(3000); continue; }
        const reader = r.body.getReader();
        let buf = new Uint8Array(0);
        for (;;) {
          const { value, done } = await reader.read();
          if (done) break;
          const joined = new Uint8Array(buf.length + value.length);
          joined.set(buf); joined.set(value, buf.length); buf = joined;
          while (buf.length >= 8) {
            const dv = new DataView(buf.buffer, buf.byteOffset, 8);
            const len = dv.getInt32(0), ms = dv.getUint32(4);
            if (buf.length < 8 + len) break;
            const jpeg = buf.slice(8, 8 + len);
            buf = buf.slice(8 + len);
            if (len === 0) continue; // the game saying it's still there
            const bmp = await createImageBitmap(new Blob([jpeg], { type: "image/jpeg" }));
            const gap = performance.now() - ms;
            offset = offset === null ? gap : Math.min(offset + 0.05, gap); // follows clock drift
            queue.push({ bmp, ms });
          }
        }
      } catch { }
      await sleep(500);
    }
  }

  // ---------- the phone's gyro: how the camera aims ----------
  // Steadied with a One Euro filter (Casiez et al., the usual one for hand-held pointing): heavy
  // smoothing when the phone is nearly still (hand shake, which zooming in magnifies), almost none
  // when it turns fast (pans stay with you). Each sample goes with when it was measured.
  let fwd = null, up = null, aimMs = 0;
  function mul(a, b) {
    const r = [];
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
    return r;
  }
  const apply = (m, v) => [m[0] * v[0] + m[1] * v[1] + m[2] * v[2], m[3] * v[0] + m[4] * v[1] + m[5] * v[2], m[6] * v[0] + m[7] * v[1] + m[8] * v[2]];
  const screenAngle = () => screen.orientation && typeof screen.orientation.angle === "number" ? screen.orientation.angle : (typeof window.orientation === "number" ? window.orientation : 0);
  // DeviceOrientation: R = Rz(alpha) Rx(beta) Ry(gamma), device -> earth (x east, y north, z up). The
  // camera looks out of the back (-z); the picture's top is the screen's top. Sent in Unity's axes (x, z, y).
  // Quaternions [w, x, y, z].
  function quat(m) {
    const t = m[0] + m[4] + m[8];
    let q;
    if (t > 0) { const s = Math.sqrt(t + 1) * 2; q = [s / 4, (m[7] - m[5]) / s, (m[2] - m[6]) / s, (m[3] - m[1]) / s]; }
    else if (m[0] > m[4] && m[0] > m[8]) { const s = Math.sqrt(1 + m[0] - m[4] - m[8]) * 2; q = [(m[7] - m[5]) / s, s / 4, (m[1] + m[3]) / s, (m[2] + m[6]) / s]; }
    else if (m[4] > m[8]) { const s = Math.sqrt(1 + m[4] - m[0] - m[8]) * 2; q = [(m[2] - m[6]) / s, (m[1] + m[3]) / s, s / 4, (m[5] + m[7]) / s]; }
    else { const s = Math.sqrt(1 + m[8] - m[0] - m[4]) * 2; q = [(m[3] - m[1]) / s, (m[2] + m[6]) / s, (m[5] + m[7]) / s, s / 4]; }
    return q;
  }
  function matrix(q) {
    const [w, x, y, z] = q;
    return [1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y),
            2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x),
            2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y)];
  }
  const dot4 = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];
  function slerp(a, b, k) {
    let d = dot4(a, b);
    if (d < 0) { b = b.map(v => -v); d = -d; }
    if (d > 0.9995) { const r = a.map((v, i) => v + (b[i] - v) * k), n = Math.hypot(...r); return r.map(v => v / n); }
    const th = Math.acos(d), s = Math.sin(th), wa = Math.sin((1 - k) * th) / s, wb = Math.sin(k * th) / s;
    return a.map((v, i) => v * wa + b[i] * wb);
  }
  const angleBetween = (a, b) => 2 * Math.acos(Math.min(1, Math.abs(dot4(a, b))));
  // Tuning: still, it settles over ~0.15 s; turning at 1 rad/s it lags only ~15 ms.
  const MIN_CUTOFF = 1.0, BETA = 10, D_CUTOFF = 1.0; // Hz (at 1x), Hz per rad/s, Hz
  const smoothing = (cutoff, dt) => 1 / (1 + 1 / (2 * Math.PI * cutoff * dt));
  let raw = null, steady = null, speed = 0, lastT = 0, motionSeen = false;
  function onOrientation(e) {
    if (e.alpha == null || e.beta == null || e.gamma == null) return;
    if (!motionSeen) { motionSeen = true; $("motion").style.display = "none"; }
    const a = e.alpha * rad, b = e.beta * rad, g = e.gamma * rad;
    const ca = Math.cos(a), sa = Math.sin(a), cb = Math.cos(b), sb = Math.sin(b), cg = Math.cos(g), sg = Math.sin(g);
    const M = mul(mul([ca, -sa, 0, sa, ca, 0, 0, 0, 1], [1, 0, 0, 0, cb, -sb, 0, sb, cb]), [cg, 0, sg, 0, 1, 0, -sg, 0, cg]);
    const now = performance.now(), q = quat(M);
    if (!steady || now - lastT > 500) { raw = steady = q; speed = 0; }
    else {
      const dt = Math.max(1e-3, (now - lastT) / 1000);
      // How fast it's turning; zoomed in, held still it's steadied harder (the shake shows more there).
      const v = angleBetween(raw, q) / dt;
      speed += (v - speed) * smoothing(D_CUTOFF, dt);
      steady = slerp(steady, q, smoothing(MIN_CUTOFF / Math.sqrt(zoom) + BETA * speed, dt));
      raw = q;
    }
    lastT = now;
    const S = matrix(steady), t = screenAngle() * rad;
    const f = apply(S, [0, 0, -1]), u = apply(S, [Math.sin(t), Math.cos(t), 0]);
    fwd = [f[0], f[2], f[1]]; up = [u[0], u[2], u[1]]; aimMs = now;
  }
  addEventListener("deviceorientation", onOrientation);
  // iPhone: motion needs a tap to allow. Touches ask until it's on (one that doesn't count as a tap,
  // like the end of a drag, is refused without asking); the first also goes full screen.
  const needsAsk = typeof DeviceOrientationEvent !== "undefined" && typeof DeviceOrientationEvent.requestPermission === "function";
  let asked = false;
  async function firstTouch() {
    if (needsAsk && !motionSeen) try { await DeviceOrientationEvent.requestPermission(); } catch { }
    if (asked) return;
    asked = true;
    try { await document.documentElement.requestFullscreen?.({ navigationUI: "hide" }); } catch { }
    keepAwake();
  }
  addEventListener("touchend", firstTouch);
  addEventListener("click", firstTouch);
  // Asked as soon as the page opens: allowed already, motion simply starts; else the card asks for the press iPhone needs.
  function askMotion(answer) {
    if (motionSeen || answer === "granted") return;
    if (answer === "denied") $("motionWhy").textContent = "Motion is blocked. Restart your browser and scan again.";
    $("motion").style.display = "flex";
  }
  if (needsAsk) DeviceOrientationEvent.requestPermission().then(askMotion, () => askMotion());
  $("allow").onclick = () => {
    DeviceOrientationEvent.requestPermission().then(r => {
      if (r === "granted") $("motion").style.display = "none";
      else askMotion(r);
    }, () => askMotion("denied"));
  };

  // ---------- touch on the picture: drag to fine-aim, hold to teleport, pinch to zoom ----------
  const onControl = el => el && el.closest && el.closest("button,#zoom");
  const DRAG = 0.4; // degrees per px at 1×: the picture moves with the finger
  const HOLD_MS = 450, SLOP = 10;
  const touches = new Map();
  let yawAcc = 0, pitchAcc = 0, lift = 0, pinch = null;
  const holdRing = $("hold");
  let holdTimer = 0;
  function cancelHold() {
    clearTimeout(holdTimer); holdTimer = 0;
    holdRing.style.display = "none"; holdRing.classList.remove("go");
  }
  function startHold(s) {
    cancelHold();
    holdRing.style.left = s.x0 + "px"; holdRing.style.top = s.y0 + "px"; holdRing.style.display = "block";
    void holdRing.getBoundingClientRect(); // so the fill animates from empty
    holdRing.classList.add("go");
    holdTimer = setTimeout(() => {
      holdTimer = 0;
      holdRing.style.display = "none"; holdRing.classList.remove("go");
      s.used = true;
      const x = (s.x0 - picture.x) / picture.w, y = (s.y0 - picture.y) / picture.h;
      if (x < 0 || y < 0 || x > 1 || y > 1) return;
      cmd("teleport:" + x.toFixed(4) + "," + y.toFixed(4));
      navigator.vibrate?.(15);
    }, HOLD_MS);
  }
  addEventListener("touchstart", e => {
    for (const t of e.changedTouches) {
      if (onControl(t.target)) continue;
      e.preventDefault();
      const s = { x: t.clientX, y: t.clientY, x0: t.clientX, y0: t.clientY, moved: false, used: false };
      touches.set(t.identifier, s);
      if (touches.size === 1) startHold(s); else cancelHold();
    }
    if (touches.size >= 2) {
      const [a, b] = [...touches.values()];
      pinch = { d: Math.hypot(a.x - b.x, a.y - b.y) || 1, zoom };
      for (const s of touches.values()) s.used = true;
    }
  }, { passive: false });
  addEventListener("touchmove", e => {
    for (const t of e.changedTouches) {
      const s = touches.get(t.identifier);
      if (!s) continue;
      e.preventDefault();
      const dx = t.clientX - s.x, dy = t.clientY - s.y;
      s.x = t.clientX; s.y = t.clientY;
      if (!s.moved && Math.hypot(s.x - s.x0, s.y - s.y0) > SLOP) { s.moved = true; cancelHold(); }
      if (touches.size === 1 && s.moved && !s.used) { yawAcc -= dx * DRAG / zoom; pitchAcc += dy * DRAG / zoom; }
    }
    if (pinch && touches.size >= 2) {
      const [a, b] = [...touches.values()];
      setZoom(pinch.zoom * Math.hypot(a.x - b.x, a.y - b.y) / pinch.d);
    }
  }, { passive: false });
  const touchEnd = e => {
    for (const t of e.changedTouches) touches.delete(t.identifier);
    if (touches.size === 0) cancelHold();
    if (touches.size < 2) pinch = null;
  };
  addEventListener("touchend", touchEnd);
  addEventListener("touchcancel", touchEnd);
  // A mouse (testing on a computer): drag to aim, wheel to zoom.
  let mouse = null;
  addEventListener("mousedown", e => { if (!onControl(e.target)) mouse = { x: e.clientX, y: e.clientY }; });
  addEventListener("mousemove", e => {
    if (!mouse) return;
    yawAcc -= (e.clientX - mouse.x) * DRAG / zoom; pitchAcc += (e.clientY - mouse.y) * DRAG / zoom;
    mouse = { x: e.clientX, y: e.clientY };
  });
  addEventListener("mouseup", () => mouse = null);
  addEventListener("wheel", e => setZoom(zoom * Math.exp(-e.deltaY * 0.0015)), { passive: true });

  function holdButton(id, v) {
    const b = $(id);
    const on = e => { e.preventDefault(); lift = v; b.classList.add("on"); };
    const off = () => { if (lift === v) lift = 0; b.classList.remove("on"); };
    b.addEventListener("touchstart", on, { passive: false }); b.addEventListener("touchend", off); b.addEventListener("touchcancel", off);
    b.addEventListener("mousedown", on); b.addEventListener("mouseup", off); b.addEventListener("mouseleave", off);
  }
  holdButton("up", 1); holdButton("down", -1);

  // ---------- zoom: presets, live value, and the dial ----------
  const ZMIN = 0.5, ZMAX = 8;
  let zoom = 1, zoomAnim = 0;
  const presets = [...document.querySelectorAll(".zp")];
  const fmt = z => (z < 1 ? "." + Math.round(z * 10) : (Math.round(z * 10) / 10).toString());
  const bucket = z => z < 1 ? 0 : z < 2 ? 1 : z < 5 ? 2 : 3;
  function setZoom(z) {
    zoom = clamp(z, ZMIN, ZMAX);
    const k = bucket(zoom);
    presets.forEach((b, i) => {
      b.classList.toggle("on", i === k);
      b.textContent = i === k ? fmt(zoom) + "×" : fmt(+b.dataset.z);
    });
    if (dialOpen) drawDial();
  }
  function animateZoom(to) {
    const from = zoom, t0 = performance.now();
    cancelAnimationFrame(zoomAnim);
    const step = () => {
      const p = Math.min(1, (performance.now() - t0) / 250), e = p < .5 ? 2 * p * p : 1 - Math.pow(-2 * p + 2, 2) / 2;
      setZoom(Math.exp(Math.log(from) + (Math.log(to) - Math.log(from)) * e));
      if (p < 1) zoomAnim = requestAnimationFrame(step);
    };
    step();
  }

  // The dial, as the iPhone camera draws it: a dark disc centred on the shutter, running on down
  // behind it (so it has no edge but its rim), ticks round the rim on a log scale turning under a
  // fixed marker, the numbers along the curve and the live value under the marker. Upright: the
  // disc's top shows above the shutter. Sideways: its left side shows, bigger zooms higher up.
  const dial = $("dial");
  let dialOpen = false, dialTimer = 0;
  const DEG_PER_LN = 26 / Math.LN2; // a doubling of zoom is 26° of the rim
  const portrait = () => innerHeight > innerWidth;
  let disc = { cx: 0, cy: 0, R: 1, base: -90 };
  function placeDial() {
    const W = innerWidth, H = innerHeight;
    dial.setAttribute("width", W); dial.setAttribute("height", H); dial.setAttribute("viewBox", `0 0 ${W} ${H}`);
    const sh = $(portrait() ? "shutterB" : "shutterR").getBoundingClientRect();
    if (portrait()) {
      const R = 0.56 * W;
      disc = { cx: W / 2, cy: sh.top - 0.63 * R + R, R, base: -90 };
    } else {
      const R = 0.56 * H;
      disc = { cx: sh.left - 0.63 * R + R, cy: sh.top + sh.height / 2, R, base: 180 };
    }
  }
  function drawDial() {
    const { cx, cy, R, base } = disc;
    const lnZ = Math.log(zoom), f = v => v.toFixed(1);
    const at = (deg, r) => [cx + Math.cos(deg * rad) * r, cy + Math.sin(deg * rad) * r];
    let out = `<defs><radialGradient id="dg" gradientUnits="userSpaceOnUse" cx="${f(cx)}" cy="${f(cy)}" r="${f(R)}">`
      + `<stop offset=".55" stop-color="#000" stop-opacity=".72"/><stop offset="1" stop-color="#000" stop-opacity=".5"/></radialGradient></defs>`
      + `<circle cx="${f(cx)}" cy="${f(cy)}" r="${f(R)}" fill="url(#dg)"/>`;
    // Ticks: finer steps where the zoom changes faster, majors at the presets.
    for (let z = ZMIN; z <= ZMAX + 1e-6; z = Math.round((z + (z < 1 ? 0.05 : z < 2 ? 0.1 : z < 5 ? 0.1 : 0.25)) * 100) / 100) {
      const off = (Math.log(z) - lnZ) * DEG_PER_LN;
      if (Math.abs(off) > 80) continue;
      const major = [0.5, 1, 2, 5, 8].includes(z);
      const fade = 1 - Math.max(0, Math.abs(off) - 45) / 35; // fades out toward the sides
      const len = major ? 18 : 10, [x1, y1] = at(base + off, R - 4), [x2, y2] = at(base + off, R - 4 - len);
      out += `<line x1="${f(x1)}" y1="${f(y1)}" x2="${f(x2)}" y2="${f(y2)}" stroke="#fff" stroke-opacity="${((major ? 0.95 : 0.4) * fade).toFixed(3)}" stroke-width="${major ? 2.2 : 1.2}" stroke-linecap="round"/>`;
      // The preset numbers along the curve; the one under the marker gives way to the live value.
      if (major && Math.abs(off) > 9) {
        const [lx, ly] = at(base + off, R - 48);
        out += `<text transform="translate(${f(lx)} ${f(ly)}) rotate(${f(off)})" fill="#fff" fill-opacity="${fade.toFixed(3)}">${fmt(z)}</text>`;
      }
    }
    // The marker on the rim and the live value under it.
    const [mx, my] = at(base, R - 2), [vx, vy] = at(base, R - 48);
    out += `<path transform="translate(${f(mx)} ${f(my)}) rotate(${base + 90})" d="M-5 0L5 0L0 11Z" fill="#ff9a1c" stroke="#ff9a1c" stroke-width="1.5" stroke-linejoin="round"/>`
      + `<text class="v" x="${f(vx)}" y="${f(vy)}">${fmt(zoom)}×</text>`;
    dial.innerHTML = out;
  }
  function openDial() {
    if (!dialOpen) { placeDial(); dialOpen = true; dial.classList.add("open"); body.classList.add("dialing"); }
    drawDial();
    clearTimeout(dialTimer);
  }
  function closeDialSoon() {
    clearTimeout(dialTimer);
    dialTimer = setTimeout(() => { dialOpen = false; dial.classList.remove("open"); body.classList.remove("dialing"); }, 1100);
  }
  // On the presets: a tap jumps to one; holding or sliding turns the dial.
  const zoomBar = $("zoom");
  let zt = null;
  const along = t => portrait() ? t.clientX : -t.clientY;
  zoomBar.addEventListener("touchstart", e => {
    e.preventDefault();
    const t = e.changedTouches[0];
    zt = { id: t.identifier, start: along(t), last: along(t), turned: false, target: e.target.closest(".zp") };
    zt.timer = setTimeout(() => { if (zt) { zt.turned = true; openDial(); } }, 300);
  }, { passive: false });
  zoomBar.addEventListener("touchmove", e => {
    if (!zt) return;
    e.preventDefault();
    const t = [...e.changedTouches].find(x => x.identifier === zt.id);
    if (!t) return;
    const p = along(t);
    if (!zt.turned && Math.abs(p - zt.start) > 8) { zt.turned = true; clearTimeout(zt.timer); openDial(); }
    if (zt.turned) {
      // Sliding left (or down, sideways) turns bigger zooms in, as on the iPhone.
      const pxPerLn = disc.R * DEG_PER_LN * rad; // the rim moves with the finger
      setZoom(Math.exp(Math.log(zoom) - (p - zt.last) / pxPerLn));
      openDial();
    }
    zt.last = p;
  }, { passive: false });
  const zoomEnd = () => {
    if (!zt) return;
    clearTimeout(zt.timer);
    if (!zt.turned && zt.target) animateZoom(+zt.target.dataset.z);
    if (zt.turned) closeDialSoon();
    zt = null;
  };
  zoomBar.addEventListener("touchend", zoomEnd);
  zoomBar.addEventListener("touchcancel", zoomEnd);
  zoomBar.addEventListener("click", e => { const b = e.target.closest(".zp"); if (b && !("ontouchstart" in window)) animateZoom(+b.dataset.z); });

  // ---------- how the phone is held decides vertical or horizontal clips ----------
  let sentShape = "";
  function shape() {
    const s = portrait() ? "portrait" : "landscape";
    if (s !== sentShape) { sentShape = s; cmd(s); }
    if (dialOpen) placeDial();
  }
  addEventListener("resize", shape);

  // ---------- talking to the game ----------
  const num = v => (Math.round(v * 1000) / 1000).toString();
  let inputSeq = Date.now(), inFlight = 0, lastAnswer = performance.now();
  function sendInput() {
    if (inFlight >= 3) return; // the browser's connections: leave room for the picture, sound and presses
    const yaw = yawAcc, pitch = pitchAcc;
    yawAcc = pitchAcc = 0;
    let b = [yaw, pitch, 0, 0, lift, zoom, 1].map(num).join(",");
    b += fwd && up ? ",1," + fwd.concat(up).map(num).join(",") + "," + aimMs.toFixed(1) : ",0";
    inFlight++;
    const abort = new AbortController(), timer = setTimeout(() => abort.abort(), 3000);
    fetch(api("/input?s=" + (++inputSeq)), { method: "POST", body: b, cache: "no-store", signal: abort.signal })
      .then(r => r.ok ? r.json() : null)
      .then(s => { if (s) { lastAnswer = performance.now(); show(s); } })
      .catch(() => { })
      .finally(() => { clearTimeout(timer); inFlight--; });
  }
  function inputs() {
    setInterval(sendInput, 16);
    setInterval(() => { if (performance.now() - lastAnswer > 3000) show({ offline: true }); }, 1000);
  }
  async function cmd(c) {
    try {
      const r = await fetch(api("/cmd?c=" + encodeURIComponent(c)), { method: "POST", cache: "no-store" });
      if (r.ok) show(await r.json());
    } catch { toast("Can't reach the game"); }
  }
  $("shutterR").onclick = $("shutterB").onclick = () => cmd("record");
  $("rider").onclick = () => cmd("rider");

  let toastTimer = 0;
  function toast(text) {
    const t = $("toast");
    t.textContent = text; t.style.display = "block";
    clearTimeout(toastTimer); toastTimer = setTimeout(() => t.style.display = "none", 2400);
  }
  function hint(text) { $("hint").textContent = text; }

  let wasSaved = false, lastMsg = "";
  function show(s) {
    const rec = s.rec >= 0;
    body.classList.toggle("recording", rec);
    body.classList.toggle("away", !!s.away && !s.offline);
    const two = n => String(n).padStart(2, "0");
    if (rec) $("rec").textContent = two(Math.floor(s.rec / 3600)) + ":" + two(Math.floor(s.rec / 60) % 60) + ":" + two(s.rec % 60);
    if (s.saved && !wasSaved) toast("Clip saved");
    wasSaved = !!s.saved;
    if (s.msg && s.msg !== lastMsg) toast(s.msg);
    lastMsg = s.msg || "";
    hint(s.offline ? "Can't reach the game. Make sure your phone is on the same network as your PC."
      : !s.replay ? "Open a replay in Jibbers"
      : performance.now() - lastFrameAt > 2500 ? "Connecting…" : "");
  }

  // ---------- keep the screen on ----------
  const keep = $("keep");
  async function keepAwake() {
    try { if ("wakeLock" in navigator) { await navigator.wakeLock.request("screen"); return; } } catch { }
    keep.src = api("/keepawake.mp4");
    try { await keep.play(); } catch { }
  }
  document.addEventListener("visibilitychange", () => { if (document.visibilityState === "visible") keepAwake(); });
  keepAwake();

  setZoom(1);
  shape();
  stream();
  inputs();
})();
</script>
</body>
</html>
""";
}
