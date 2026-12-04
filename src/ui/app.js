'use strict';
// VN Hook Translator — window interface. The program sends {type, data}; we send {cmd, data, id}.

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
const icon = (name, cls = '') => `<svg class="${cls}" viewBox="0 0 256 256" fill="currentColor" aria-hidden="true">${ICONS[name] || ''}</svg>`;
const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };
const HIDDEN = '•••  hidden (Hide program is on)  •••';

function fillIcons(root = document) {
  for (const el of $$('[data-icon]', root)) {
    if (el.dataset.iconDone) continue;
    el.insertAdjacentHTML('afterbegin', icon(el.dataset.icon));
    el.dataset.iconDone = '1';
  }
}

// ------------------------------------------------------------------ bridge

const host = window.chrome && window.chrome.webview;
let nextRequest = 1;
const pending = new Map();
function send(cmd, data) { if (host) host.postMessage({ cmd, data: data || {} }); }
function request(cmd, data) {
  return new Promise(resolve => {
    if (!host) { resolve(null); return; }
    const id = nextRequest++;
    pending.set(id, resolve);
    host.postMessage({ cmd, data: data || {}, id });
  });
}
const on = {};
if (host) host.addEventListener('message', e => {
  const m = e.data;
  if (!m || !m.type) return;
  if (m.type === 'reply') {
    const r = pending.get(m.data.id);
    pending.delete(m.data.id);
    if (r) r(m.data.result);
    return;
  }
  const fn = on[m.type];
  if (fn) { try { fn(m.data); } catch (err) { reportError(m.type + ': ' + (err && err.stack || err)); } }
});
// Script errors end up in the program's log, where they can be found.
function reportError(text) { send('uiError', { text: String(text).slice(0, 2000) }); }
window.addEventListener('error', e => reportError(e.message + ' (' + String(e.filename || '').split('/').pop() + ':' + e.lineno + ')'));
window.addEventListener('unhandledrejection', e => reportError(e.reason && e.reason.stack || e.reason));

const app = { settings: {}, lists: {}, page: '', state: null, spoiler: false };

// ------------------------------------------------------------------ spring

// Damped spring, integrated in small steps so it stays stable at any frame rate. It keeps its velocity
// when the target changes mid-flight, so interrupted animations turn around smoothly.
class Spring {
  constructor(value, onFrame) {
    this.x = value; this.v = 0; this.target = value;
    this.k = 300; this.c = 24; this.onFrame = onFrame; this.raf = 0;
  }
  to(target, k, c) {
    this.target = target; this.k = k; this.c = c;
    if (!this.raf) { this.last = performance.now(); this.raf = requestAnimationFrame(t => this.step(t)); }
  }
  jump(value) {
    cancelAnimationFrame(this.raf); this.raf = 0;
    this.x = this.target = value; this.v = 0; this.onFrame(value);
  }
  step(now) {
    let dt = Math.min(0.05, (now - this.last) / 1000);
    this.last = now;
    while (dt > 0) {
      const h = Math.min(1 / 600, dt);
      this.v += (-this.k * (this.x - this.target) - this.c * this.v) * h;
      this.x += this.v * h;
      dt -= h;
    }
    if (Math.abs(this.x - this.target) < 0.02 && Math.abs(this.v) < 0.3) {
      this.x = this.target; this.v = 0; this.raf = 0; this.onFrame(this.x);
      return;
    }
    this.onFrame(this.x);
    this.raf = requestAnimationFrame(t => this.step(t));
  }
}

// ------------------------------------------------------------------ window chrome

(function windowChrome() {
  const bar = $('#titlebar');
  let lastDown = 0, lastX = 0, lastY = 0;
  bar.addEventListener('mousedown', e => {
    if (app.lists.nativeDrag) return;   // the window moves by itself (app-region: drag)
    if (e.button !== 0 || e.target.closest('button, input, .select')) return;
    const now = performance.now();
    // Our own double-click check: the system move loop swallows the second click's events.
    if (now - lastDown < 420 && Math.abs(e.screenX - lastX) < 6 && Math.abs(e.screenY - lastY) < 6) {
      lastDown = 0;
      send('win', { what: 'max' });
      return;
    }
    lastDown = now; lastX = e.screenX; lastY = e.screenY;
    send('win', { what: 'drag' });
  });
  for (const b of $$('[data-win]')) b.addEventListener('click', () => send('win', { what: b.dataset.win }));
  for (const d of $$('#resizeEdges > div')) d.addEventListener('mousedown', e => {
    if (e.button === 0) { e.preventDefault(); send('win', { what: 'resize', edge: d.dataset.edge }); }
  });
  $('#hookChip').addEventListener('click', () => showPage('live'));
})();

on.win = d => document.body.classList.toggle('maximized', !!d.max);

// ------------------------------------------------------------------ sidebar

// page, label, line under the page title
const NAV = [
  ['live', 'Live', 'the line on screen and everything read so far'],
  ['engine', 'AI engine', 'who translates, and what takes over when it fails'],
  ['translator', 'Translator', 'language, context and notes for this game'],
  ['ingame', 'In-game text', 'how translations appear inside the game'],
  ['translations', 'Translations', 'every line in this game’s translation file'],
  ['hooks', 'Text hooks', 'which of the game’s text threads get translated'],
  ['automation', 'Automation', 'let the game play itself and translate everything'],
  ['log', 'Log', 'what the program has been doing'],
];

const nav = (function sidebar() {
  const el = $('#nav'), list = $('#navList'), glass = $('.rail-glass', el), foot = $('#navFoot');
  for (const [page, label] of NAV) {
    const b = document.createElement('button');
    b.className = 'nav-item';
    b.dataset.page = page;
    b.innerHTML = icon(page + 'O', 'i-off') + icon(page, 'i-on') + `<span>${esc(label)}</span>`;
    b.addEventListener('click', () => showPage(page));
    list.appendChild(b);
  }
  const NARROW = 64, WIDE = 222;
  // Measured on the reference app: opening is a quick spring with a visible overshoot (~8%),
  // closing a softer one (~4%).
  const spring = new Spring(NARROW, w => {
    el.style.width = w.toFixed(2) + 'px';
    const p = clamp((w - NARROW) / 70, 0, 1);
    glass.style.opacity = (p * p * (3 - 2 * p)).toFixed(3);
    el.style.setProperty('--open', clamp((w - NARROW - 20) / 90, 0, 1).toFixed(3));
    foot.style.opacity = clamp((w - 130) / 70, 0, 1).toFixed(3);
  });
  // the accent mark slides to the active page
  const mark = document.createElement('div');
  mark.className = 'nav-mark';
  list.appendChild(mark);
  const markSpring = new Spring(-100, y => { mark.style.transform = `translateY(${y.toFixed(2)}px)`; });
  let marked = false;
  let hover = false, focus = false;
  const update = () => {
    if (hover || focus) spring.to(WIDE, 404, 25.1);
    else spring.to(NARROW, 202, 20.2);
  };
  el.addEventListener('mouseenter', () => { hover = true; update(); });
  el.addEventListener('mouseleave', () => { hover = false; update(); });
  el.addEventListener('focusin', e => { focus = e.target.matches(':focus-visible'); update(); });
  el.addEventListener('focusout', () => { focus = false; update(); });
  const placeMark = (instant) => {
    const b = $('.nav-item.active', list);
    if (!b) return;
    const y = b.offsetTop + (b.offsetHeight - 20) / 2;
    if (instant || !marked) markSpring.jump(y); else markSpring.to(y, 380, 30);
    marked = true;
  };
  window.addEventListener('resize', () => placeMark(true));
  return {
    setActive: p => {
      $$('.nav-item', list).forEach(b => b.classList.toggle('active', b.dataset.page === p));
      mark.style.opacity = list.querySelector('.nav-item[data-page="' + p + '"]') ? '' : '0';   // nothing to mark on the welcome page
      placeMark(false);
    },
  };
})();

function showPage(name) {
  if (!name || name === app.page) return;
  if (name === 'welcome' && app.welcomeGone) name = 'live';
  const next = $(`.page[data-page="${name}"]`);
  if (!next) return;
  if (name !== 'welcome' && !app.welcomeGone) {
    // the welcome page is only for when the app opens: once you go anywhere else it's gone for good
    app.welcomeGone = true;
    const w = $('.page[data-page="welcome"]');
    if (w) setTimeout(() => w.remove(), 400);
    document.body.classList.remove('intro');
  }
  Menu.close(true);
  for (const p of $$('.page')) if (p !== next) p.classList.remove('active');
  next.classList.add('active');
  app.page = name;
  nav.setActive(name);
  const info = NAV.find(n => n[0] === name) || ['welcome', 'Welcome', 'where to get started'];
  $('#pageTitle').textContent = info[1];
  $('#pageSub').textContent = info[2];
  const title = $('.page-title');
  title.classList.remove('swap'); void title.offsetWidth; title.classList.add('swap');
  if (name === 'translations') Rows.shown();
  if (name === 'log') Log.toBottom();
  updateFades();
}

on.nav = page => showPage(page);

// Pages that scroll fade out at the bottom edge until you reach it.
function updateFades() {
  for (const s of $$('.page.active .page-scroll, .page.active .live-list, .page.active .vlist, .page.active .hook-list')) {
    const more = s.scrollHeight - s.clientHeight - s.scrollTop > 2;
    s.classList.toggle('scroll-fade', more);
  }
}
document.addEventListener('scroll', debounce(updateFades, 30), true);
window.addEventListener('resize', debounce(() => { updateFades(); Rows.render(); Menu.close(true); }, 60));

// ------------------------------------------------------------------ dropdown menu

const Menu = {
  cur: null,
  open(anchor, items, value, onPick, opts = {}) {
    this.close(true);
    const m = document.createElement('div');
    m.className = 'menu';
    if (!items.length) m.innerHTML = `<div class="menu-empty">${esc(opts.empty || 'Nothing to pick')}</div>`;
    items.forEach((it, i) => {
      const d = document.createElement('div');
      d.className = 'menu-item' + (it.value === value ? ' sel' : '');
      d.innerHTML = `<span class="mi-text">${esc(it.label)}${it.sub ? `<small>${esc(it.sub)}</small>` : ''}</span>${icon('check', 'mi-check')}`;
      d.addEventListener('mousedown', e => e.preventDefault());
      d.addEventListener('click', () => { this.close(); onPick(it.value, it); });
      d.addEventListener('mousemove', () => this.mark(i, false));
      m.appendChild(d);
    });
    $('#menuLayer').appendChild(m);
    const r = anchor.getBoundingClientRect();
    m.style.minWidth = Math.max(r.width, 180) + 'px';
    m.style.maxWidth = Math.max(r.width, 420) + 'px';
    const h = m.offsetHeight, w = m.offsetWidth;
    const below = innerHeight - r.bottom - 10;
    if (h > below && r.top - 10 > below) { m.classList.add('up'); m.style.top = Math.max(8, r.top - h - 6) + 'px'; }
    else m.style.top = (r.bottom + 6) + 'px';
    m.style.left = clamp(r.left, 8, innerWidth - w - 8) + 'px';
    const sel = $('.menu-item.sel', m);
    if (sel) sel.scrollIntoView({ block: 'nearest' });
    anchor.classList.add('open');
    this.cur = { m, anchor, items, onPick, onClose: opts.onClose, idx: items.findIndex(it => it.value === value) };
  },
  mark(i, scroll = true) {
    if (!this.cur) return;
    const rows = $$('.menu-item', this.cur.m);
    this.cur.idx = clamp(i, 0, rows.length - 1);
    rows.forEach((r, j) => r.classList.toggle('kbd', j === this.cur.idx));
    if (scroll && rows[this.cur.idx]) rows[this.cur.idx].scrollIntoView({ block: 'nearest' });
  },
  key(e) {
    if (!this.cur) return false;
    if (e.key === 'Escape') { this.close(); return true; }
    if (e.key === 'ArrowDown') { this.mark(this.cur.idx + 1); return true; }
    if (e.key === 'ArrowUp') { this.mark(this.cur.idx - 1); return true; }
    if (e.key === 'Enter') {
      const it = this.cur.items[this.cur.idx];
      const pick = this.cur.onPick;
      this.close();
      if (it) pick(it.value, it);
      return true;
    }
    return false;
  },
  close(instant) {
    if (!this.cur) return;
    const { m, anchor, onClose } = this.cur;
    this.cur = null;
    anchor.classList.remove('open');
    if (instant) m.remove();
    else { m.classList.add('closing'); setTimeout(() => m.remove(), 130); }
    if (onClose) onClose();
  },
};
document.addEventListener('mousedown', e => {
  if (Menu.cur && !Menu.cur.m.contains(e.target) && !Menu.cur.anchor.contains(e.target)) Menu.close();
}, true);
window.addEventListener('blur', () => Menu.close(true));

// ------------------------------------------------------------------ controls

const bound = {};   // setting name -> [{set(value)}]
function bind(key, ctl) { (bound[key] = bound[key] || []).push(ctl); }
function setSetting(key, value) {
  app.settings[key] = typeof value === 'string' ? value.trim() : value;
  send('set', { key, value });
  // keeps twins in step (e.g. "Change text in game" is on two pages); a focused text box keeps what's typed
  for (const c of bound[key] || []) c.set(app.settings[key]);
  afterSetting([key]);
}

class Select {
  constructor(el, opts = {}) {
    this.el = el;
    this.options = [];
    this.value = undefined;
    this.onPick = opts.onPick;
    this.placeholder = opts.placeholder || 'Pick…';
    const label = el.dataset.label;
    el.tabIndex = 0;
    el.innerHTML = `<div class="sel-body">${label ? `<span class="sel-label">${esc(label)}</span>` : ''}<span class="sel-value"></span></div>${icon('caret', 'sel-caret')}`;
    this.valueEl = $('.sel-value', el);
    el.addEventListener('click', () => this.toggle());
    el.addEventListener('keydown', e => {
      if (Menu.cur && Menu.cur.anchor === el && Menu.key(e)) { e.preventDefault(); return; }
      if (e.key === 'Enter' || e.key === ' ' || e.key === 'ArrowDown') { e.preventDefault(); this.open(); }
    });
  }
  setOptions(list) { this.options = list; this.render(); }
  setValue(v) { this.value = v; this.render(); }
  setDisabled(off) { this.el.classList.toggle('disabled', !!off); }
  render() {
    const o = this.options.find(o => o.value === this.value);
    this.valueEl.innerHTML = o ? esc(o.label) + (o.sub ? `<small>${esc(o.sub)}</small>` : '') : `<span style="color:var(--muted);font-weight:500">${esc(this.placeholder)}</span>`;
  }
  toggle() { if (Menu.cur && Menu.cur.anchor === this.el) Menu.close(); else this.open(); }
  open() {
    if (this.el.classList.contains('disabled')) return;
    Menu.open(this.el, this.options, this.value, v => { this.setValue(v); if (this.onPick) this.onPick(v); }, { empty: this.placeholder });
  }
}

class Combo {
  constructor(el, opts = {}) {
    this.el = el;
    this.suggest = opts.suggest || (() => []);
    el.innerHTML = `<input class="input" spellcheck="false"><button class="combo-btn" tabindex="-1" title="Suggestions">${icon('caret')}</button>`;
    this.input = $('input', el);
    $('.combo-btn', el).addEventListener('click', () => this.toggle());
    this.input.addEventListener('keydown', e => {
      if (Menu.cur && Menu.cur.anchor === el && Menu.key(e)) { e.preventDefault(); return; }
      if (e.key === 'ArrowDown' && e.altKey) { e.preventDefault(); this.open(); }
    });
  }
  toggle() { if (Menu.cur && Menu.cur.anchor === this.el) Menu.close(); else this.open(); }
  open(list) {
    const items = (list || this.suggest()).map(v => ({ value: v, label: v }));
    Menu.open(this.el, items, this.input.value.trim(), v => {
      this.input.value = v;
      this.input.dispatchEvent(new Event('change', { bubbles: true }));
    }, { empty: 'No suggestions' });
  }
}

class Num {
  constructor(el) {
    const d = el.dataset;
    this.el = el;
    this.min = +d.min; this.max = +d.max; this.step = +(d.step || 1); this.dec = +(d.dec || 0);
    el.innerHTML = `<button tabindex="-1" aria-label="less">${icon('minus')}</button><input spellcheck="false">${d.unit ? `<span class="unit">${esc(d.unit)}</span>` : ''}<button tabindex="-1" aria-label="more">${icon('plus')}</button>`;
    const [minus, plus] = $$('button', el);
    this.input = $('input', el);
    const hold = (btn, dir) => {
      let t1, t2;
      const stop = () => { clearTimeout(t1); clearInterval(t2); };
      btn.addEventListener('mousedown', e => {
        if (e.button !== 0) return;
        e.preventDefault();
        this.nudge(dir);
        t1 = setTimeout(() => { t2 = setInterval(() => this.nudge(dir), 60); }, 380);
      });
      btn.addEventListener('mouseup', stop);
      btn.addEventListener('mouseleave', stop);
    };
    hold(minus, -1); hold(plus, 1);
    this.input.addEventListener('change', () => this.commit(parseFloat(this.input.value.replace(',', '.'))));
    this.input.addEventListener('keydown', e => {
      if (e.key === 'ArrowUp') { e.preventDefault(); this.nudge(1); }
      if (e.key === 'ArrowDown') { e.preventDefault(); this.nudge(-1); }
      if (e.key === 'Enter') this.input.blur();
    });
    el.addEventListener('wheel', e => { if (document.activeElement === this.input) { e.preventDefault(); this.nudge(e.deltaY < 0 ? 1 : -1); } }, { passive: false });
    if (d.key) bind(d.key, this);
  }
  fmt(v) { return Number(v).toFixed(this.dec); }
  set(v) { this.value = +v; if (document.activeElement !== this.input) this.input.value = this.fmt(v); }
  nudge(dir) { this.commit((isNaN(this.value) ? this.min : this.value) + dir * this.step); }
  commit(v) {
    if (isNaN(v)) v = this.value;
    v = clamp(Math.round(v / this.step) * this.step, this.min, this.max);
    v = +v.toFixed(Math.max(this.dec, 3));
    this.value = v;
    this.input.value = this.fmt(v);
    if (this.el.dataset.key) setSetting(this.el.dataset.key, v);
  }
}

class Slider {
  constructor(el) {
    const d = el.dataset;
    this.el = el;
    el.innerHTML = `<input type="range" min="${d.min}" max="${d.max}" step="${d.step}"><span class="slider-val"></span>`;
    this.input = $('input', el);
    this.val = $('.slider-val', el);
    let raf = 0;
    this.input.addEventListener('input', () => {
      this.paint();
      cancelAnimationFrame(raf);
      raf = requestAnimationFrame(() => setSetting(d.key, +this.input.value));
    });
    bind(d.key, this);
  }
  set(v) { this.input.value = v; this.paint(); }
  paint() {
    const v = +this.input.value, min = +this.input.min, max = +this.input.max;
    this.input.style.setProperty('--fill', ((v - min) / (max - min) * 100) + '%');
    this.val.textContent = v.toFixed(2);
  }
}

function setupControls() {
  fillIcons();
  // switches and text boxes bound straight to a setting
  for (const inp of $$('input[type=checkbox][data-key]')) {
    inp.addEventListener('change', () => setSetting(inp.dataset.key, inp.checked));
    bind(inp.dataset.key, { set: v => { inp.checked = !!v; } });
  }
  for (const inp of $$('input.input[data-key], textarea[data-key]')) {
    const key = inp.dataset.key;
    const push = () => { if (app.settings[key] !== inp.value.trim()) setSetting(key, inp.value); };
    if (inp.dataset.commit !== 'change') inp.addEventListener('input', debounce(push, 300));
    inp.addEventListener('change', push);
    inp.addEventListener('keydown', e => { if (e.key === 'Enter' && inp.tagName === 'INPUT') { push(); inp.blur(); } });
    bind(key, { set: v => { if (document.activeElement !== inp) inp.value = v ?? ''; } });
  }
  for (const el of $$('.num')) new Num(el);
  for (const el of $$('.slider')) new Slider(el);
  for (const b of $$('[data-cmd]')) b.addEventListener('click', () => {
    if (b.classList.contains('icon-btn')) { b.classList.remove('spin'); void b.offsetWidth; b.classList.add('spin'); }
    send(b.dataset.cmd);
  });
  // key fields: one eye button shows or hides all of them
  let reveal = false;
  for (const b of $$('[data-reveal]')) b.addEventListener('click', () => {
    reveal = !reveal;
    for (const i of $$('.secret')) i.type = reveal ? 'text' : 'password';
    for (const x of $$('[data-reveal]')) { x.classList.toggle('on', reveal); x.innerHTML = icon(reveal ? 'eyeOff' : 'eye'); }
  });
  Tooltip.attach();
}

// selects whose choices come from the program
const selects = {};
function sourceOptions(src) {
  const L = app.lists;
  const idx = list => (list || []).map((label, i) => ({ value: i, label }));
  switch (src) {
    case 'engines': return idx(L.engines);
    case 'fallbacks': return [{ value: -1, label: 'Nothing (the line is retried later)' }].concat(idx(L.engines));
    case 'displayModes': return idx(L.displayModes);
    case 'overlayPositions': return idx(L.overlayPositions);
    case 'overlayColors': return idx(L.overlayColors);
    case 'overlayAligns': return idx(L.overlayAligns);
    case 'autoModes': return idx(L.autoModes);
    case 'choices': return idx(L.choices);
    case 'efforts': return (L.efforts || []).map(v => ({ value: v, label: v }));
  }
  return [];
}

function setupSelects() {
  for (const el of $$('.select[data-key]')) {
    const key = el.dataset.key;
    const s = new Select(el, { onPick: v => setSetting(key, v) });
    s.setOptions(sourceOptions(el.dataset.source));
    bind(key, { set: v => s.setValue(v) });
    selects[key] = s;
  }
  for (const el of $$('.combo[data-key]')) {
    const key = el.dataset.key;
    const c = new Combo(el, { suggest: () => el.dataset.source === 'models' ? (app.lists.models || []) : (app.llmModels || []) });
    const push = () => { if (app.settings[key] !== c.input.value.trim()) setSetting(key, c.input.value); };
    c.input.addEventListener('input', debounce(push, 300));
    c.input.addEventListener('change', push);
    bind(key, { set: v => { if (document.activeElement !== c.input) c.input.value = v ?? ''; } });
    if (key === 'LlmModel') app.llmCombo = c;
  }
}

function applySettings(d) {
  Object.assign(app.settings, d);
  for (const [k, v] of Object.entries(d)) for (const c of bound[k] || []) c.set(v);
  afterSetting(Object.keys(d));
}

// things on the page that depend on settings
function afterSetting(keys) {
  const s = app.settings;
  if (keys.some(k => k === 'Engine' || k === 'FallbackEngine')) {
    const used = k => s.Engine === k || (s.FallbackEngine >= 0 && s.FallbackEngine === k);
    for (const c of $$('[data-engine]')) c.classList.toggle('shown', used(+c.dataset.engine));
    const short = (app.lists.engineShort || [])[s.Engine] || 'AI';
    $('#useAiLabel').textContent = 'Translate new lines with ' + short;
  }
  if (keys.includes('DisplayMode')) {
    // the Overlay card only matters in overlay mode (the last entry of Show in game)
    for (const c of $$('[data-overlay-card]')) c.classList.toggle('shown', s.DisplayMode === 4);
  }
  if (keys.includes('OverlayAutoPlace')) updateAutoPlace();
  if (keys.includes('LlmPreset')) {
    const p = (app.lists.presets || []).find(p => p.name === s.LlmPreset);
    app.preset.setValue(s.LlmPreset);
    $('#presetHelp').textContent = p ? p.help + (p.keyHint ? '\nKey: ' + p.keyHint : '') : '';
    app.llmModels = [];
  }
}

// ------------------------------------------------------------------ tooltip

const Tooltip = {
  attach() {
    const tip = $('#tooltip');
    let timer, cur;
    const hide = () => { clearTimeout(timer); tip.classList.remove('show'); cur = null; };
    document.addEventListener('mouseover', e => {
      const t = e.target.closest('[data-tip]');
      if (t === cur) return;
      hide();
      if (!t) return;
      cur = t;
      timer = setTimeout(() => {
        tip.textContent = t.dataset.tip;
        const r = t.getBoundingClientRect();
        tip.style.left = '0px'; tip.style.top = '0px';
        const w = tip.offsetWidth, h = tip.offsetHeight;
        const below = r.bottom + 8 + h < innerHeight;
        tip.style.left = clamp(r.left + 12, 8, innerWidth - w - 8) + 'px';
        tip.style.top = (below ? r.bottom + 8 : r.top - h - 8) + 'px';
        tip.classList.add('show');
      }, 550);
    });
    document.addEventListener('mousedown', hide, true);
  },
};

// ------------------------------------------------------------------ init from the program

on.init = d => {
  app.lists = d;
  app.preset = new Select($('#presetSelect'), { onPick: name => send('llm.preset', { name }) });
  app.preset.setOptions((d.presets || []).map(p => ({ value: p.name, label: p.name })));
  if (!app.selectsReady) { setupSelects(); app.selectsReady = true; }
  else for (const [k, s] of Object.entries(selects)) s.setOptions(sourceOptions(s.el.dataset.source));
  applySettings(d.settings || {});
  afterSetting(['Engine', 'LlmPreset']);
  $('#navFoot').textContent = 'VN Hook Translator ' + (d.version || '');
  document.body.classList.toggle('maximized', !!d.max);
  document.body.classList.toggle('native-drag', !!d.nativeDrag);
  if (!d.page && !app.page && !app.welcomeGone) document.body.classList.add('intro');
  showPage(d.page || app.page || (app.welcomeGone ? 'live' : 'welcome'));
  requestAnimationFrame(() => requestAnimationFrame(() => document.body.classList.remove('booting')));
};

on.settings = d => applySettings(d);

// ------------------------------------------------------------------ live page: game + hook

const gameSelect = new Select($('#gameSelect'), {
  placeholder: 'No game window found — start the game, then press ↻',
  onPick: pid => send('games.select', { pid }),
});

on.games = d => {
  gameSelect.placeholder = (d.list || []).length ? 'Pick the game…' : 'No game window found — start the game, then press ↻';
  gameSelect.setOptions((d.list || []).map(g => ({
    value: g.pid,
    label: g.title || g.exe,
    sub: [g.exe, 'PID ' + g.pid, g.is32 ? '32-bit' : '', g.kirikiri ? 'KiriKiri' : '', g.saved ? 'has a translation' : ''].filter(Boolean).join(' · '),
  })));
  gameSelect.setValue(d.selected || undefined);
};

on.state = st => {
  const was = app.state;
  app.state = st;
  const chip = $('#hookChip');
  chip.dataset.kind = st.kind;
  $('.txt', chip).textContent = st.chip + (st.kind === 'ok' && st.project ? ' · ' + st.project.name : '');
  const note = $('#hookText');
  note.textContent = st.text;
  note.title = st.text;
  note.dataset.kind = st.kind;
  $('#btnAttach').disabled = !st.canAttach;
  $('#btnDetach').disabled = !st.canDetach;
  if (was && was.attached && !st.attached) Hooks.reset([]);
};

on.queue = q => {
  const el = $('#tbQueue');
  el.textContent = q.text;
  el.classList.toggle('busy', !!q.busy);
};
on.usage = text => { $('#tbUsage').textContent = text; $('#usageBig').textContent = text || '—'; };
on.login = d => { const el = $('#loginText'); el.textContent = d.text; el.dataset.kind = d.kind; };

// ------------------------------------------------------------------ live page: lines

function statusKind(s, failed) {
  s = s || '';
  if (failed || s.startsWith('failed')) return 'bad';
  if (s.startsWith('translating') || s.startsWith('queued')) return 'busy';
  if (s.startsWith('translated')) return 'ok';
  if (s === 'from translation file') return 'file';
  return 'idle';
}

const Live = {
  rows: new Map(),   // id -> {d, el}
  currentId: 0,
  shownId: 0,
  list: $('#liveList'),
  upsert(d, isNew) {
    let r = this.rows.get(d.id);
    if (!r) {
      const el = document.createElement('div');
      el.className = 'live-row' + (isNew ? ' new' : '');
      el.addEventListener('click', () => this.show(d.id, true));
      r = { d, el };
      this.rows.set(d.id, r);
      this.list.insertBefore(el, this.list.firstChild);
      while (this.rows.size > 300) {
        const [oldId, old] = this.rows.entries().next().value;
        old.el.remove();
        this.rows.delete(oldId);
      }
    }
    r.d = d;
    this.paint(r);
    if (d.current) { this.currentId = d.id; this.show(d.id, false); }
    else if (this.shownId === d.id) this.renderCurrent();
    this.counts();
  },
  paint(r) {
    const d = r.d, hide = app.spoiler;
    r.el.classList.toggle('failed', !!d.failed);
    r.el.innerHTML =
      `<span class="t-time">${esc(d.time)}</span>` +
      `<span><span class="tag" data-kind="${statusKind(d.status, d.failed)}" title="${esc(d.status)}">${esc(d.status || '—')}</span></span>` +
      `<span class="t-o${hide ? ' masked' : ''}">${esc(hide ? HIDDEN : d.o.replace(/\s*\n\s*/g, ' '))}</span>` +
      `<span class="t-t${hide && d.t ? ' masked' : ''}">${esc(hide ? (d.t ? HIDDEN : '') : d.t.replace(/\s*\n\s*/g, ' '))}</span>`;
  },
  show(id, pinned) {
    const changed = id !== this.shownId;
    this.shownId = id;
    for (const [k, r] of this.rows) r.el.classList.toggle('sel', pinned && k === id);
    this.renderCurrent(changed);
  },
  renderCurrent(animate) {
    const r = this.rows.get(this.shownId);
    const o = $('#curOriginal'), t = $('#curTranslation'), pill = $('#currentPill');
    if (!r) return;
    const d = r.d;
    if (app.spoiler) {
      o.innerHTML = `<span class="masked">${HIDDEN}</span>`;
      t.innerHTML = `<span class="masked">${HIDDEN}</span>`;
    } else {
      o.textContent = d.o;
      if (d.t) t.textContent = d.t;
      else t.innerHTML = `<span class="placeholder">(${esc(d.status)})</span>`;
    }
    pill.hidden = !d.status;
    pill.textContent = d.status;
    pill.dataset.kind = statusKind(d.status, d.failed);
    if (animate) for (const p of [o, t]) { p.classList.remove('swap'); void p.offsetWidth; p.classList.add('swap'); }
  },
  counts() {
    $('#liveEmpty').hidden = this.rows.size > 0;
    $('#liveCount').textContent = this.rows.size ? this.rows.size + (this.rows.size === 1 ? ' line' : ' lines') : '';
  },
  reset(list) {
    for (const r of this.rows.values()) r.el.remove();
    this.rows.clear();
    this.shownId = 0;
    for (const d of list) this.upsert(d, false);
    this.counts();
  },
  repaint() { for (const r of this.rows.values()) this.paint(r); this.renderCurrent(false); },
};

on.live = d => Live.upsert(d, !Live.rows.has(d.id));
on.liveReset = list => Live.reset(list || []);

// ------------------------------------------------------------------ engine page

$$('[data-test]').forEach(b => b.addEventListener('click', () =>
  send('engine.test', { fallback: b.dataset.test === '1', text: $('#testText').value })));
on.engineTest = d => {
  const el = $('#testResult');
  el.dataset.kind = d.state;
  el.textContent = d.text;
  for (const b of $$('[data-test]')) b.disabled = d.state === 'busy';
};
$('#btnFetchModels').addEventListener('click', async () => {
  const b = $('#btnFetchModels');
  b.disabled = true;
  const list = await request('llm.models');
  b.disabled = false;
  if (list && list.length) {
    app.llmModels = list;
    app.llmCombo.open(list);
    toast(list.length + ' model(s) found', 'ok');
  }
});

// ------------------------------------------------------------------ in-game page: finding the text box

app.autoPlace = { status: '', found: false };
function updateAutoPlace() {
  const on = !!app.settings.OverlayAutoPlace, a = app.autoPlace;
  const box = $('#autoPlace');
  box.classList.toggle('shown', on && !!a.status);
  box.classList.toggle('found', a.found);
  $('#autoPlaceStatus').textContent = a.status || '';
  // the manual position only applies until the text box is found
  for (const el of $$('[data-manual-place]')) el.classList.toggle('dim', on && a.found);
}
on.overlayAuto = d => { app.autoPlace = { status: d.status || '', found: !!d.found }; updateAutoPlace(); };

// ------------------------------------------------------------------ welcome page

const PRESETS = {
  // what the program is set up with now: the overlay box over the game's text
  box: {
    DisplayMode: 4, OverlayAutoPlace: true, OverlayAnimate: true, OverlayBlur: true, OverlayBgOpacity: 0,
    OverlayShowOriginal: true, OverlayOutline: true, OverlayAlign: 0, OverlayTextSpeed: 60, OverlayFontSize: 30,
    OverlayColor: 1, ReplaceNames: true, StaticText: true,
  },
  // every piece of text replaced inside the game itself
  hook: { DisplayMode: 0, ReplaceInGame: true, ReplaceNames: true, StaticText: true },
};
for (const b of $$('[data-preset]')) b.addEventListener('click', () => {
  for (const [k, v] of Object.entries(PRESETS[b.dataset.preset])) setSetting(k, v);
  for (const o of $$('[data-preset]')) o.classList.toggle('chosen', o === b);
  $('#welPresetNote').textContent = (b.dataset.preset === 'box' ? 'Box preset' : 'Hooking preset') +
    ' applied — it takes effect in the game right away. You can fine-tune it on the In-game text page.';
});
for (const a of $$('[data-go]')) a.addEventListener('click', () => showPage(a.dataset.go));

// ------------------------------------------------------------------ automation page: route log

on.routes = list => {
  const box = $('#routeList');
  box.innerHTML = '';
  if (!list || !list.length) { box.innerHTML = '<div class="route-empty">No runs logged yet.</div>'; return; }
  for (const r of list.slice().reverse()) {
    const row = document.createElement('div');
    row.className = 'route-row' + (r.finished ? ' done' : '');
    row.innerHTML = `<b>Run ${r.n}</b><span class="picks">${esc(r.picks)}</span><span class="state">${r.finished ? 'reached the end' : 'stopped'}${r.date ? ' · ' + esc(r.date) : ''}</span>`;
    box.appendChild(row);
  }
};

// ------------------------------------------------------------------ in-game page: character names

const names = $('#names');
let namesFile = null;
on.names = d => {
  if (document.activeElement !== names || namesFile !== d.for) names.value = d.text || '';
  namesFile = d.for;
  names.disabled = !d.enabled;
  const pill = $('#namesFor');
  pill.textContent = d.enabled ? 'for ' + d.for : 'no game selected';
  pill.dataset.kind = d.enabled ? 'file' : 'idle';
};
names.addEventListener('input', debounce(() => send('names.set', { text: names.value }), 250));
names.addEventListener('focus', () => send('notes.focus', { on: true }));
names.addEventListener('blur', () => { send('names.set', { text: names.value }); send('notes.focus', { on: false }); });

// ------------------------------------------------------------------ translator page: notes

const notes = $('#notes');
let notesFile = null;
on.notes = d => {
  if (document.activeElement !== notes || notesFile !== d.for) notes.value = d.text || '';
  notesFile = d.for;
  notes.disabled = !d.enabled;
  const pill = $('#notesFor');
  pill.textContent = d.enabled ? 'for ' + d.for : 'no game selected';
  pill.dataset.kind = d.enabled ? 'file' : 'idle';
};
notes.addEventListener('input', debounce(() => send('notes.set', { text: notes.value }), 250));
notes.addEventListener('focus', () => send('notes.focus', { on: true }));
notes.addEventListener('blur', () => { send('notes.set', { text: notes.value }); send('notes.focus', { on: false }); });

// ------------------------------------------------------------------ translations page (virtual list)

const Rows = {
  H: 40, PAGE: 100,
  list: $('#rowList'), space: $('#rowSpace'),
  count: 0, filter: '', file: '', gen: 0,
  pages: new Map(),     // page -> {rows, gen}
  loading: new Set(),
  els: new Map(),       // index -> element
  sel: new Set(), anchor: -1,
  dirty: true, editor: null,

  shown() { if (this.dirty) this.refresh(); else this.render(); },
  refresh() { this.dirty = false; this.gen++; this.render(); if (!this.count) this.ensure(0); },
  reset() { this.pages.clear(); this.sel.clear(); this.anchor = -1; this.count = 0; this.list.scrollTop = 0; this.refresh(); this.updateSel(); },
  row(i) { const p = this.pages.get(Math.floor(i / this.PAGE)); return p ? p.rows[i % this.PAGE] : null; },
  ensure(page) {
    const p = this.pages.get(page);
    if ((p && p.gen === this.gen) || this.loading.has(page)) return;
    this.loading.add(page);
    const gen = this.gen, filter = this.filter;
    request('rows', { filter, offset: page * this.PAGE, count: this.PAGE }).then(r => {
      this.loading.delete(page);
      if (!r || filter !== this.filter) return;
      if (this.file && r.file !== this.file) { this.pages.clear(); this.sel.clear(); this.updateSel(); }
      this.file = r.file;
      this.pages.set(page, { rows: r.rows, gen });
      this.count = r.count;
      $('#rowInfo').textContent = r.info;
      $('#rowFile').textContent = r.file;
      $('#rowFile').title = r.file;
      const empty = r.count === 0;
      $('#rowEmpty').hidden = !empty;
      $('#rowEmptyText').textContent = !r.file ? 'Pick a game (or import a translation file) to see its lines.'
        : filter ? 'Nothing matches “' + filter + '”.' : 'Lines appear here as the game is translated.';
      if (gen !== this.gen) this.ensure(page);
      this.render();
    });
  },
  render() {
    if (app.page !== 'translations') return;
    this.space.style.height = (this.count * this.H) + 'px';
    const top = this.list.scrollTop, h = this.list.clientHeight || 600;
    const first = Math.max(0, Math.floor(top / this.H) - 4);
    const last = Math.min(this.count - 1, Math.ceil((top + h) / this.H) + 4);
    for (let p = Math.floor(first / this.PAGE); p <= Math.floor(Math.max(first, last) / this.PAGE); p++) this.ensure(p);
    for (const [i, el] of this.els) if (i < first || i > last) { el.remove(); this.els.delete(i); }
    for (let i = first; i <= last; i++) {
      const d = this.row(i);
      let el = this.els.get(i);
      if (!el) {
        el = document.createElement('div');
        el.className = 'vrow';
        el.style.top = (i * this.H) + 'px';
        el.dataset.i = i;
        this.space.appendChild(el);
        this.els.set(i, el);
      }
      const key = d ? (app.spoiler ? 'H' : '') + d.n + '\u0001' + d.o + '\u0001' + d.t + '\u0001' + d.by : '';
      if (el.dataset.key !== key) {
        el.dataset.key = key;
        if (!d) el.innerHTML = `<span class="r-n">${i + 1}</span><span></span><span></span><span></span>`;
        else {
          const hide = app.spoiler;
          el.innerHTML = `<span class="r-n">${d.n}</span>` +
            `<span class="r-o${hide ? ' masked' : ''}">${esc(hide ? HIDDEN : d.o.replace(/\s*\n\s*/g, ' '))}</span>` +
            `<span class="r-t${hide ? ' masked' : d.t ? '' : ' none'}">${esc(hide ? HIDDEN : d.t ? d.t.replace(/\s*\n\s*/g, ' ') : 'not translated yet')}</span>` +
            `<span class="r-by">${esc(d.by)}</span>`;
        }
      }
      el.classList.toggle('sel', this.sel.has(i));
    }
  },
  click(i, e) {
    if (e.shiftKey && this.anchor >= 0) {
      if (!e.ctrlKey) this.sel.clear();
      for (let k = Math.min(i, this.anchor); k <= Math.max(i, this.anchor); k++) this.sel.add(k);
    } else if (e.ctrlKey) {
      if (this.sel.has(i)) this.sel.delete(i); else this.sel.add(i);
      this.anchor = i;
    } else { this.sel.clear(); this.sel.add(i); this.anchor = i; }
    this.updateSel();
    this.render();
  },
  updateSel() {
    const n = this.sel.size;
    $('#rowSel').textContent = n ? n + ' selected' : '';
    $('#btnRetranslate').disabled = !n || app.spoiler;
    $('#btnDelete').disabled = !n;
  },
  async selectedOriginals() {
    const idx = Array.from(this.sel).sort((a, b) => a - b);
    const need = new Set(idx.map(i => Math.floor(i / this.PAGE)).filter(p => !this.pages.has(p)));
    for (const p of need) {
      const r = await request('rows', { filter: this.filter, offset: p * this.PAGE, count: this.PAGE });
      if (r) this.pages.set(p, { rows: r.rows, gen: this.gen });
    }
    return idx.map(i => this.row(i)).filter(Boolean).map(d => d.o);
  },
  edit(i) {
    const d = this.row(i);
    if (!d || app.spoiler) return;
    this.closeEditor(false);
    const el = this.els.get(i);
    const cell = el && $('.r-t', el);
    if (!cell) return;
    const ta = document.createElement('textarea');
    ta.className = 'row-editor selectable';
    ta.value = d.t;
    const lr = this.list.getBoundingClientRect(), cr = cell.getBoundingClientRect();
    ta.style.left = (cr.left - lr.left - 12) + 'px';
    ta.style.width = (cr.width + 24) + 'px';
    ta.style.top = (i * this.H + 2) + 'px';
    ta.style.height = '36px';
    this.space.appendChild(ta);
    const fit = () => { ta.style.height = '36px'; ta.style.height = Math.min(170, ta.scrollHeight + 2) + 'px'; };
    fit();
    ta.addEventListener('input', fit);
    ta.focus();
    ta.setSelectionRange(ta.value.length, ta.value.length);
    this.editor = { ta, i, d };
    ta.addEventListener('keydown', e => {
      if (e.key === 'Escape') { e.preventDefault(); this.closeEditor(false); this.list.focus(); }
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); this.closeEditor(true); this.list.focus(); }
      e.stopPropagation();
    });
    ta.addEventListener('blur', () => this.closeEditor(true));
  },
  closeEditor(save) {
    const ed = this.editor;
    if (!ed) return;
    this.editor = null;
    ed.ta.remove();
    const v = ed.ta.value.trim();
    if (save && v !== ed.d.t) {
      send('rows.edit', { file: this.file, o: ed.d.o, t: v });
      ed.d.t = v; ed.d.by = 'manual';
      const el = this.els.get(ed.i);
      if (el) { el.dataset.key = ''; el.classList.remove('flash'); void el.offsetWidth; el.classList.add('flash'); }
      this.render();
    }
  },
};

Rows.list.addEventListener('scroll', () => { Rows.closeEditor(true); Rows.render(); });
Rows.list.addEventListener('mousedown', e => {
  const el = e.target.closest('.vrow');
  if (!el || e.button !== 0) return;
  Rows.list.focus();
  Rows.click(+el.dataset.i, e);
});
Rows.list.addEventListener('dblclick', e => {
  const el = e.target.closest('.vrow');
  if (el) Rows.edit(+el.dataset.i);
});
Rows.list.addEventListener('keydown', async e => {
  if (e.target !== Rows.list) return;
  if (e.key === 'Delete') { e.preventDefault(); $('#btnDelete').click(); }
  else if (e.key === 'F2' && Rows.sel.size) { e.preventDefault(); Rows.edit(Rows.anchor >= 0 ? Rows.anchor : Math.min(...Rows.sel)); }
  else if (e.key === 'a' && e.ctrlKey) { e.preventDefault(); for (let i = 0; i < Rows.count; i++) Rows.sel.add(i); Rows.updateSel(); Rows.render(); }
  else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    const i = clamp((Rows.anchor < 0 ? -1 : Rows.anchor) + (e.key === 'ArrowDown' ? 1 : -1), 0, Rows.count - 1);
    Rows.click(i, { shiftKey: e.shiftKey, ctrlKey: false });
    if (!e.shiftKey) Rows.anchor = i;
    const top = i * Rows.H;
    if (top < Rows.list.scrollTop) Rows.list.scrollTop = top;
    else if (top + Rows.H > Rows.list.scrollTop + Rows.list.clientHeight) Rows.list.scrollTop = top + Rows.H - Rows.list.clientHeight;
  }
});
$('#rowSearch').addEventListener('input', debounce(() => { Rows.filter = $('#rowSearch').value.trim(); Rows.reset(); }, 220));
$('#btnDelete').addEventListener('click', async () => {
  const items = await Rows.selectedOriginals();
  if (items.length) send('rows.delete', { file: Rows.file, items });
});
$('#btnRetranslate').addEventListener('click', async () => {
  const items = await Rows.selectedOriginals();
  if (items.length) send('rows.retranslate', { file: Rows.file, items });
});
on.rowsVersion = () => {
  Rows.dirty = true;
  if (app.page === 'translations') Rows.refresh();
};
on.rowsDeleted = () => { Rows.sel.clear(); Rows.anchor = -1; Rows.updateSel(); };

// ------------------------------------------------------------------ text hooks page

const Hooks = {
  rows: new Map(),
  list: $('#hookList'),
  upsert(d) {
    let r = this.rows.get(d.key);
    if (!r) {
      const el = document.createElement('div');
      el.className = 'hook-row new';
      el.addEventListener('click', () => {
        const cur = this.rows.get(d.key).d;
        cur.selected = !cur.selected;
        this.paint(this.rows.get(d.key));
        send('thread.select', { key: d.key, selected: cur.selected });
      });
      r = { d, el };
      this.rows.set(d.key, r);
      this.list.appendChild(el);
    }
    r.d = d;
    this.paint(r);
    $('#hookEmpty').hidden = this.rows.size > 0;
  },
  paint(r) {
    const d = r.d, hide = app.spoiler;
    r.el.classList.toggle('on', !!d.selected);
    r.el.innerHTML =
      `<span class="check">${icon('check')}</span>` +
      `<span class="h-name" title="${esc(d.name)}">${esc(d.name)}${d.kind ? `<span class="h-kind">${d.kind === 'names' ? 'name box' : 'static text'}</span>` : ''}</span>` +
      `<span><span class="tag" data-kind="${d.embeddable ? 'ok' : 'idle'}">${d.embeddable ? 'yes' : 'no'}</span></span>` +
      `<span class="h-count">${d.count}</span>` +
      `<span class="h-last${hide ? ' masked' : ''}" title="${hide ? '' : esc(d.last)}">${esc(hide ? HIDDEN : d.last)}</span>` +
      `<span class="h-code" title="${esc(d.code)}">${esc(d.code)}</span>`;
  },
  remove(key) {
    const r = this.rows.get(key);
    if (r) { r.el.remove(); this.rows.delete(key); }
    $('#hookEmpty').hidden = this.rows.size > 0;
  },
  reset(list) {
    for (const r of this.rows.values()) r.el.remove();
    this.rows.clear();
    for (const d of list) this.upsert(d);
    $('#hookEmpty').hidden = this.rows.size > 0;
  },
};
on.thread = d => Hooks.upsert(d);
on.threadGone = key => Hooks.remove(key);
on.threadsReset = list => Hooks.reset(list || []);
$('#btnInsertHook').addEventListener('click', () => {
  const code = $('#hookCode').value.trim();
  if (code) send('hook.code', { code });
});
$('#hookCode').addEventListener('keydown', e => { if (e.key === 'Enter') $('#btnInsertHook').click(); });

// ------------------------------------------------------------------ automation page

on.auto = d => {
  $('#autoStatus').textContent = d.status;
  $('#autoSummary').textContent = d.summary || (d.running ? '' : 'Plays the game by itself and makes sure every line gets translated.');
  $('#autoIco').dataset.kind = d.kind;
  $('#btnAutoStart').disabled = d.running;
  const pause = $('#btnAutoPause');
  pause.disabled = !d.running;
  $('.lbl', pause).textContent = d.pauseText;
  const ic = d.paused ? 'play' : 'pause';
  if (pause.dataset.ic !== ic) { pause.dataset.ic = ic; pause.firstElementChild.outerHTML = icon(ic); }
  const stop = $('#btnAutoStop');
  stop.disabled = !d.running;
  $('.lbl', stop).textContent = d.stopText;
  if (selects.AutoMode) selects.AutoMode.setDisabled(d.running);
  $('#btnCollected').disabled = d.running;
  $('#untranslated').textContent = d.untranslated > 0 ? d.untranslated + ' collected line(s) waiting for a translation' : 'none waiting';
  $('#autoMute').checked = d.mute;
  $('#autoHide').checked = d.hide;
};
$('#autoMute').addEventListener('change', e => send('auto.mute', { on: e.target.checked }));
$('#autoHide').addEventListener('change', e => send('auto.hide', { on: e.target.checked }));

on.spoiler = onOff => {
  app.spoiler = !!onOff;
  document.body.classList.toggle('spoiler', app.spoiler);
  Live.repaint();
  for (const r of Hooks.rows.values()) Hooks.paint(r);
  for (const el of Rows.els.values()) el.dataset.key = '';
  Rows.closeEditor(false);
  Rows.render();
  Rows.updateSel();
};

// ------------------------------------------------------------------ log

const Log = {
  el: $('#log'),
  line(text) {
    const div = document.createElement('div');
    const m = /^(\d\d:\d\d:\d\d)  ([\s\S]*)$/.exec(text);
    if (m) div.innerHTML = `<span class="t">${m[1]}</span>  ${esc(m[2])}`;
    else div.textContent = text;
    return div;
  },
  add(text) {
    const near = this.el.scrollHeight - this.el.clientHeight - this.el.scrollTop < 40;
    this.el.appendChild(this.line(text));
    while (this.el.childElementCount > 2000) this.el.firstElementChild.remove();
    if (near) this.toBottom();
  },
  reset(lines) {
    this.el.textContent = '';
    const f = document.createDocumentFragment();
    for (const l of lines.slice(-2000)) f.appendChild(this.line(l));
    this.el.appendChild(f);
    this.toBottom();
  },
  toBottom() { requestAnimationFrame(() => { this.el.scrollTop = this.el.scrollHeight; }); },
};
on.log = line => Log.add(line);
on.logReset = lines => Log.reset(lines || []);
$('#btnCopyLog').addEventListener('click', () => {
  navigator.clipboard.writeText(Array.from(Log.el.children).map(d => d.textContent).join('\r\n'))
    .then(() => toast('Log copied', 'ok'), () => toast('Couldn\u2019t copy the log', 'warn'));
});

// ------------------------------------------------------------------ toasts

function toast(text, kind = 'info') {
  const t = document.createElement('div');
  t.className = 'toast';
  t.dataset.kind = kind;
  const ic = kind === 'ok' ? 'ok' : kind === 'warn' ? 'warnFill' : kind === 'error' ? 'bad' : 'infoFill';
  t.innerHTML = icon(ic) + `<span>${esc(text)}</span>`;
  $('#toasts').appendChild(t);
  const sp = new Spring(1, x => { t.style.transform = `translateX(${(x * 380).toFixed(1)}px)`; t.style.opacity = (1 - x * .8).toFixed(3); });
  sp.jump(1);
  sp.to(0, 320, 26);
  let gone = false;
  const close = () => {
    if (gone) return;
    gone = true;
    t.style.transition = 'opacity .2s, transform .25s cubic-bezier(.4,0,1,1)';
    t.style.opacity = '0';
    t.style.transform = 'translateX(40px)';
    setTimeout(() => t.remove(), 260);
  };
  t.addEventListener('click', close);
  setTimeout(close, Math.min(9000, 3500 + text.length * 40));
}
on.toast = d => toast(d.text, d.kind);

// ------------------------------------------------------------------ dialogs

const Dialog = {
  queue: [], cur: null,
  show(d) { this.queue.push(d); if (!this.cur) this.next(); },
  next() {
    const d = this.queue.shift();
    if (!d) return;
    this.cur = d;
    Menu.close(true);
    const modal = $('#modal');
    const ic = d.kind === 'error' ? 'bad' : d.kind === 'warn' ? 'warnFill' : d.kind === 'question' ? 'question' : d.kind === 'ok' ? 'ok' : 'infoFill';
    modal.innerHTML = `<div class="modal-shade"></div><div class="dialog" data-kind="${esc(d.kind)}">` +
      `<div class="dialog-head"><span class="dialog-ico">${icon(ic)}</span><h3>${esc(d.title)}</h3></div>` +
      `<p class="selectable">${esc(d.text)}</p><div class="dialog-btns"></div></div>`;
    const btns = $('.dialog-btns', modal);
    d.buttons.forEach((label, i) => {
      const b = document.createElement('button');
      b.className = 'btn' + (i === 0 ? ' primary' : '');
      b.textContent = label;
      b.addEventListener('click', () => this.close(i));
      btns.appendChild(b);
    });
    modal.hidden = false;
    modal.classList.remove('closing');
    const box = $('.dialog', modal);
    const sp = new Spring(0, x => { box.style.opacity = clamp(x * 1.6, 0, 1).toFixed(3); box.style.transform = `translateY(${((1 - x) * 14).toFixed(2)}px) scale(${(0.92 + 0.08 * x).toFixed(4)})`; });
    sp.jump(0);
    sp.to(1, 380, 26);
    $('.btn', btns).focus();
  },
  close(button) {
    const d = this.cur;
    if (!d) return;
    this.cur = null;
    send('dialog', { id: d.id, button });
    const modal = $('#modal'), box = $('.dialog', modal);
    modal.classList.add('closing');
    box.style.transition = 'opacity .14s, transform .16s ease-in';
    box.style.opacity = '0';
    box.style.transform = 'scale(.96)';
    setTimeout(() => { if (!this.cur) { modal.hidden = true; modal.innerHTML = ''; } this.next(); }, 150);
  },
};
on.dialog = d => Dialog.show(d);

// ------------------------------------------------------------------ keyboard, context menu, boot

document.addEventListener('keydown', e => {
  if (Dialog.cur) {
    if (e.key === 'Escape') { e.preventDefault(); Dialog.close(-1); }
    return;
  }
  if (Menu.cur && Menu.key(e)) { e.preventDefault(); return; }
  if (e.ctrlKey && !e.altKey && e.key >= '1' && e.key <= '8') { e.preventDefault(); showPage(NAV[+e.key - 1][0]); }
  if (e.ctrlKey && e.key.toLowerCase() === 'f' && app.page === 'translations') { e.preventDefault(); $('#rowSearch').focus(); }
});
document.addEventListener('contextmenu', e => {
  const t = e.target;
  const text = t.closest('input, textarea') || (String(window.getSelection()).length && t.closest('.selectable'));
  if (!text) e.preventDefault();
});
document.addEventListener('dragstart', e => e.preventDefault());
document.addEventListener('mousedown', e => {
  if (e.button === 1) e.preventDefault();   // no autoscroll
});

document.body.classList.add('booting');
setupControls();
Live.counts();
if (host) send('ready');
else showPage('live');
