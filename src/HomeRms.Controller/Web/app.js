// Home RMS web console (Central Hub). Plain ES2020, no dependencies, no inline handlers.
// XSS safety: every value from the API is rendered with textContent / DOM properties; HTML strings are never
// used with data. URLs are built with encodeURIComponent. State-changing calls carry the CSRF header.
'use strict';

(() => {
  const CSRF = 'X-HomeRms-Request';
  // UI language (i18n.js): tr() translates exact UI texts; every DOM text goes through h() below.
  const I18N = window.HomeRmsI18n || { lang: 'en', rtl: false, tr: s => s, T: (f, ...a) => f.replace(/\{(\d)\}/g, (m, i) => a[i] ?? ''), setLanguage: () => {} };
  const tr = I18N.tr;
  const TRANSLATED_ATTRS = new Set(['placeholder', 'title', 'aria-label']);
  const app = document.getElementById('app');
  const toasts = document.getElementById('toasts');

  const state = {
    authed: false,
    overview: null,
    endpoints: [],
    cleanups: [],
    epFilter: { text: '', chip: 'all' },
    shellHistory: [],
    deploy: { selected: new Map(), targets: new Set(), jobId: null, opts: { silent: true, machineScope: false, upgrade: true } },
  };

  // ---------------- Local preferences (this browser only): favourites, recent sessions, thumbnails ----------------
  const store = {
    get(key, fallback) { try { const v = JSON.parse(localStorage.getItem('homerms.' + key)); return v ?? fallback; } catch { return fallback; } },
    set(key, value) { try { localStorage.setItem('homerms.' + key, JSON.stringify(value)); } catch { /* full or blocked */ } },
    del(key) { try { localStorage.removeItem('homerms.' + key); } catch { /* ignore */ } },
  };
  const favs = () => new Set(store.get('favourites', []));
  function toggleFav(id) {
    const f = favs();
    if (f.has(id)) f.delete(id); else f.add(id);
    store.set('favourites', [...f]);
    return f.has(id);
  }
  function addRecent(id) {
    const list = store.get('recents', []).filter(r => r.id !== id);
    list.unshift({ id, t: Date.now() });
    store.set('recents', list.slice(0, 12));
  }
  const thumbOf = id => store.get('thumb.' + id, null);

  // ---------------- DOM helpers ----------------
  function h(tag, props, ...kids) {
    const el = document.createElement(tag);
    if (props) {
      for (const [k, v] of Object.entries(props)) {
        if (v === undefined || v === null || v === false) continue;
        if (k === 'class') el.className = v;
        else if (k === 'text') el.textContent = tr(String(v));
        else if (k === 'style') Object.assign(el.style, v);
        else if (k === 'dataset') Object.assign(el.dataset, v);
        else if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2), v);
        else if (k in el && typeof v !== 'string') el[k] = v;
        else el.setAttribute(k, v === true ? '' : TRANSLATED_ATTRS.has(k) ? tr(String(v)) : String(v));
      }
    }
    append(el, kids);
    return el;
  }
  function append(el, kids) {
    for (const k of kids.flat(Infinity)) {
      if (k === null || k === undefined || k === false) continue;
      el.appendChild(k instanceof Node ? k : document.createTextNode(tr(String(k))));
    }
    return el;
  }
  function clear(el) { while (el.firstChild) el.removeChild(el.firstChild); return el; }

  /** English / עברית switch (reloads the page in the other language; the choice is remembered). */
  function langToggle(cls = '') {
    const other = I18N.lang === 'he' ? 'en' : 'he';
    return h('button', {
      type: 'button', class: 'btn lang-toggle ' + cls, lang: other, title: 'Language / שפה', 'aria-label': 'Language / שפה',
      onclick: () => I18N.setLanguage(other),
    }, h('span', { text: other === 'he' ? 'עברית' : 'English' }));
  }

  // ---------------- Theme (Aurora Glass dark by default, Aurora Light on request; remembered) ----------------
  const THEME_KEY = 'homerms.theme';
  let theme = 'dark';
  try { theme = localStorage.getItem(THEME_KEY) === 'light' ? 'light' : 'dark'; } catch { /* storage blocked */ }
  function applyTheme() {
    document.documentElement.dataset.theme = theme;
    const meta = document.querySelector('meta[name="theme-color"]');
    if (meta) meta.setAttribute('content', theme === 'light' ? '#F4F6FB' : '#0B1020');
  }
  applyTheme();
  /** Sun / moon button that flips between Aurora dark and Aurora Light. */
  function themeToggle(cls = '') {
    const label = () => (theme === 'light' ? 'Dark theme' : 'Light theme');
    const b = h('button', { type: 'button', class: 'btn icon theme-toggle ' + cls, title: label(), 'aria-label': label() }, icon(theme === 'light' ? 'moon' : 'sun'));
    b.addEventListener('click', () => setTheme(theme === 'light' ? 'dark' : 'light'));
    return b;
  }
  function setTheme(next) {
    theme = next === 'light' ? 'light' : 'dark';
    try { localStorage.setItem(THEME_KEY, theme); } catch { /* ignore */ }
    applyTheme();
    const label = theme === 'light' ? 'Dark theme' : 'Light theme';
    for (const t of document.querySelectorAll('.theme-toggle')) {
      t.replaceChildren(icon(theme === 'light' ? 'moon' : 'sun'));
      t.title = tr(label);
      t.setAttribute('aria-label', tr(label));
    }
  }

  const ICONS = {
    home: 'M3 11l9-8 9 8v9a1 1 0 0 1-1 1h-5v-6H9v6H4a1 1 0 0 1-1-1z',
    server: 'M4 4h16v6H4zM4 14h16v6H4zM8 7h.01M8 17h.01',
    deploy: 'M12 3v12m0 0l-4-4m4 4l4-4M5 21h14',
    power: 'M12 3v9M6.3 6.3a8 8 0 1 0 11.4 0',
    restart: 'M4 12a8 8 0 1 0 2.3-5.7L4 8.6M4 4v4.6h4.6',
    sleep: 'M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z',
    lock: 'M6 11h12v9H6zM8 11V8a4 4 0 0 1 8 0v3',
    wake: 'M12 2v4M12 18v4M4.9 4.9l2.8 2.8M16.3 16.3l2.8 2.8M2 12h4M18 12h4M4.9 19.1l2.8-2.8M16.3 7.7l2.8-2.8',
    logoff: 'M15 4h4v16h-4M10 8l-4 4 4 4M6 12h10',
    cancel: 'M6 6l12 12M18 6L6 18',
    refresh: 'M20 11a8 8 0 0 0-14.9-3M4 4v4h4M4 13a8 8 0 0 0 14.9 3M20 20v-4h-4',
    folder: 'M3 6h6l2 2h10v11H3z',
    file: 'M6 3h8l4 4v14H6zM14 3v4h4',
    up: 'M12 19V5M5 12l7-7 7 7',
    upload: 'M12 16V4m0 0L8 8m4-4l4 4M5 20h14',
    download: 'M12 4v12m0 0l-4-4m4 4l4-4M5 20h14',
    search: 'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM21 21l-5-5',
    signout: 'M10 4H5v16h5M15 8l4 4-4 4M19 12H9',
    play: 'M7 5l12 7-12 7z',
    sun: 'M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8zM12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4',
    moon: 'M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z',
    monitor: 'M3 5h18v11H3zM8 20h8M12 16v4',
    pulse: 'M3 12h4l3-7 4 14 3-7h4',
    offline: 'M3 3l18 18M8.5 16.4a5 5 0 0 1 7 0M5 12.9a10 10 0 0 1 4.2-2.6M19 12.9a10 10 0 0 0-2.4-1.7M2 8.8a15 15 0 0 1 4.2-2.6M12 20h.01',
    cpu: 'M7 7h10v10H7zM10 10h4v4h-4zM9 2v3M15 2v3M9 19v3M15 19v3M2 9h3M2 15h3M19 9h3M19 15h3',
    memory: 'M3 8h18v9H3zM7 8V5M12 8V5M17 8V5M7 12h2M11 12h2M15 12h2M6 17v2M18 17v2',
    bell: 'M6 16V11a6 6 0 0 1 12 0v5l2 2H4zM10 21h4',
    disk: 'M4 6a8 3 0 1 0 16 0 8 3 0 1 0-16 0M4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3',
    network: 'M12 3v6M5 21v-4h14v4M12 9v8M5 17v-2h14v2M9 3h6v6H9z',
    shield: 'M12 3l8 3v6c0 4.5-3.4 8.3-8 9-4.6-.7-8-4.5-8-9V6z',
    terminal: 'M4 5h16v14H4zM8 10l3 2-3 2M13 15h3',
    linux: 'M12 3c-2 0-3.2 1.8-3.2 4.2 0 1.7-.8 2.8-2 4.5C5.6 13.4 5 15 5.4 16.6 6 19 8.6 21 12 21s6-2 6.6-4.4c.4-1.6-.2-3.2-1.4-4.9-1.2-1.7-2-2.8-2-4.5C15.2 4.8 14 3 12 3zM10.5 8h.01M13.5 8h.01',
    windows: 'M3 5.5l7.5-1v7H3zM12.5 4.2L21 3v8.5h-8.5zM3 12.5h7.5v7L3 18.5zM12.5 12.5H21V21l-8.5-1.2z',
    back: 'M15 5l-7 7 7 7',
    star: 'M12 3.5l2.6 5.3 5.9.9-4.3 4.1 1 5.8-5.2-2.7-5.2 2.7 1-5.8-4.3-4.1 5.9-.9z',
    gear: 'M12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6zM19.4 13.5l1.6 1.2-2 3.4-1.9-.7a7 7 0 0 1-2 1.2L14.8 21h-4l-.3-2.4a7 7 0 0 1-2-1.2l-1.9.7-2-3.4 1.6-1.2a7 7 0 0 1 0-2.4L4.6 9.9l2-3.4 1.9.7a7 7 0 0 1 2-1.2L10.8 3h4l.3 2.4a7 7 0 0 1 2 1.2l1.9-.7 2 3.4-1.6 1.2a7 7 0 0 1 0 2.4z',
    fit: 'M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5',
    actual: 'M8 4H4v4M16 4h4v4M8 20H4v-4M16 20h4v-4M9 9h6v6H9z',
    fullscreen: 'M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5',
    pause: 'M8 5v14M16 5v14',
    eye: 'M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12zM12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6z',
    link: 'M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1',
    arrow: 'M5 12h14M13 6l6 6-6 6',
    clock: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM12 7v5l3 2',
    globe: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM3 12h18M12 3c2.5 2.7 3.5 5.7 3.5 9s-1 6.3-3.5 9c-2.5-2.7-3.5-5.7-3.5-9s1-6.3 3.5-9z',
  };
  function icon(name) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('fill', 'none');
    svg.setAttribute('stroke', 'currentColor');
    svg.setAttribute('stroke-width', '1.8');
    svg.setAttribute('stroke-linecap', 'round');
    svg.setAttribute('stroke-linejoin', 'round');
    svg.setAttribute('aria-hidden', 'true');
    const p = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    p.setAttribute('d', ICONS[name] || '');
    svg.appendChild(p);
    return svg;
  }
  function btn(label, onclick, opts = {}) {
    return h('button', { type: 'button', class: 'btn ' + (opts.cls || ''), onclick, disabled: opts.disabled, title: opts.title },
      opts.icon ? icon(opts.icon) : null, label ? h('span', { text: label }) : null);
  }

  // ---------------- Formatting ----------------
  function fmtBytes(b) {
    b = Number(b) || 0;
    if (b >= 1 << 30) return (b / (1 << 30)).toFixed(1) + ' GB';
    if (b >= 1 << 20) return (b / (1 << 20)).toFixed(1) + ' MB';
    if (b >= 1 << 10) return Math.round(b / 1024) + ' KB';
    return b + ' B';
  }
  function fmtRate(b) { return fmtBytes(b) + '/s'; }
  function fmtAgo(iso) {
    if (!iso) return 'never';
    const t = new Date(iso).getTime();
    if (!t) return 'never';
    const s = Math.max(0, (Date.now() - t) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return Math.floor(s / 60) + ' min ago';
    if (s < 86400) return Math.floor(s / 3600) + ' h ago';
    return new Date(t).toLocaleString();
  }
  function fmtUptime(sec) {
    sec = Number(sec) || 0;
    if (!sec) return '--';
    const d = Math.floor(sec / 86400), hh = Math.floor((sec % 86400) / 3600), m = Math.floor((sec % 3600) / 60);
    return d ? `${d}d ${hh}h` : hh ? `${hh}h ${m}m` : `${m}m`;
  }
  function fmtDate(ms) { return ms ? new Date(Number(ms)).toLocaleString() : ''; }

  // ---------------- Toasts / dialogs ----------------
  function toast(text, kind = '') {
    const t = h('div', { class: 'toast ' + kind, text });
    toasts.appendChild(t);
    setTimeout(() => t.remove(), kind === 'err' ? 7000 : 4000);
  }
  function dialog({ title, message, confirm = 'OK', danger = false, input = null, cancel = 'Cancel' }) {
    return new Promise(resolve => {
      let field = null;
      const close = v => { back.remove(); document.removeEventListener('keydown', onKey); resolve(v); };
      const ok = () => close(input !== null ? field.value : true);
      const onKey = e => { if (e.key === 'Escape') close(null); if (e.key === 'Enter' && input !== null) ok(); };
      if (input !== null) field = h('input', { class: 'input', value: input, 'aria-label': title });
      const back = h('div', { class: 'backdrop', onclick: e => { if (e.target === back) close(null); } },
        h('div', { class: 'panel dialog', role: 'dialog', 'aria-modal': 'true' },
          h('h3', { text: title }),
          message ? h('p', { text: message }) : null,
          field,
          h('div', { class: 'row' },
            btn(cancel, () => close(null)),
            btn(confirm, ok, { cls: danger ? 'danger' : 'primary' }))));
      document.body.appendChild(back);
      document.addEventListener('keydown', onKey);
      (field || back.querySelector('.btn.primary, .btn.danger')).focus();
      if (field) field.select();
    });
  }

  // ---------------- API ----------------
  class ApiError extends Error {
    constructor(message, status, code) { super(message); this.status = status; this.code = code; }
  }
  async function api(path, { method = 'GET', body } = {}) {
    const opt = { method, headers: {}, credentials: 'same-origin', cache: 'no-store' };
    if (method !== 'GET') opt.headers[CSRF] = '1';
    if (body !== undefined) { opt.headers['Content-Type'] = 'application/json'; opt.body = JSON.stringify(body); }
    let r;
    try { r = await fetch(path, opt); }
    catch { throw new ApiError('The hub is not reachable.', 0, 'network'); }
    if (r.status === 401) { onSignedOut(); throw new ApiError('Sign-in required.', 401, 'auth'); }
    let data = null;
    try { data = await r.json(); } catch { /* not JSON */ }
    if (!r.ok || (data && data.ok === false)) throw new ApiError((data && data.error) || `Request failed (HTTP ${r.status}).`, r.status, data && data.code);
    return data;
  }
  const ep = id => '/api/v2/endpoints/' + encodeURIComponent(id);

  // ---------------- Lifecycle ----------------
  function every(ms, fn) {
    // A view that is left while it was still loading must not keep polling: stop when the route changes.
    const owner = location.hash;
    const t = setInterval(() => {
      if (location.hash !== owner) { clearInterval(t); return; }
      if (!document.hidden) fn();
    }, ms);
    state.cleanups.push(() => clearInterval(t));
  }
  function runCleanups() { for (const c of state.cleanups.splice(0)) { try { c(); } catch { /* ignore */ } } }
  function onSignedOut() {
    if (!state.authed) return;
    state.authed = false;
    runCleanups();
    renderSignIn();
  }

  // ---------------- Sign-in ----------------
  async function boot() {
    try {
      const r = await fetch('/api/auth/status', { cache: 'no-store' });
      const s = await r.json();
      state.authed = !!s.authenticated;
    } catch { state.authed = false; }
    if (state.authed) route(); else renderSignIn();
  }

  function renderSignIn(message) {
    runCleanups();
    const code = h('input', { class: 'input', type: 'password', autocomplete: 'off', placeholder: 'Access key or 2FA code', 'aria-label': 'Access key or 2FA code' });
    const remember = h('input', { type: 'checkbox', checked: true });
    const err = h('div', { class: 'error-box hidden' });
    const submit = async () => {
      err.classList.add('hidden');
      try {
        const r = await fetch('/api/auth/verify', {
          method: 'POST', headers: { 'Content-Type': 'application/json', [CSRF]: '1' },
          body: JSON.stringify({ code: code.value, remember: remember.checked }),
        });
        const b = await r.json().catch(() => ({}));
        if (!r.ok) throw new Error(b.error || 'Sign-in failed.');
        state.authed = true;
        code.value = '';
        route();
      } catch (e) {
        err.textContent = tr(e.message);
        err.classList.remove('hidden');
      }
    };
    code.addEventListener('keydown', e => { if (e.key === 'Enter') submit(); });
    clear(app).appendChild(h('div', { class: 'signin' },
      h('main', { class: 'panel' },
        h('div', { class: 'brand' }, h('div', { class: 'logo' }, icon('home')), h('div', { class: 'grow' }, 'Home RMS', h('small', { text: 'Web console' })),
          h('div', { class: 'row' }, themeToggle('small'), langToggle('small'))),
        h('h1', { text: 'Sign in' }),
        h('div', { class: 'lead', text: message || 'Enter the hub access key (Controller: About / Server & PKI) or a 6-digit 2FA or backup code.' }),
        code,
        h('label', { class: 'check' }, remember, 'Keep me signed in on this device'),
        err,
        btn('Sign in', submit, { cls: 'primary' }),
        h('div', { class: 'fine' }, icon('shield'), h('span', { text: 'Your home, your consent' })))));
    code.focus();
  }

  async function signOut() {
    try { await fetch('/api/auth/logout', { method: 'POST', headers: { [CSRF]: '1' } }); } catch { /* ignore */ }
    state.authed = false;
    renderSignIn('You are signed out.');
  }

  // ---------------- Layout & routing ----------------
  function parseRoute() {
    const parts = (location.hash || '#/home').replace(/^#\/?/, '').split('/').map(decodeURIComponent);
    return { view: parts[0] || 'home', id: parts[1], tab: parts[2] };
  }

  function layout(title, sub, actions) {
    const r = parseRoute();
    const nav = [['home', 'Home', 'home'], ['devices', 'Devices', 'monitor'], ['overview', 'Fleet', 'pulse'], ['deploy', 'Deploy', 'deploy'], ['settings', 'Settings', 'gear']];
    const mobileNav = nav.filter(([v]) => v === 'home' || v === 'devices' || v === 'settings');
    const isActive = v => r.view === v || (v === 'devices' && (r.view === 'e' || r.view === 'endpoints'));
    const navItem = ([v, label, ic]) => h('a', {
      class: 'item' + (isActive(v) ? ' active' : ''), href: '#/' + v, 'aria-current': isActive(v) ? 'page' : null,
    }, icon(ic), label);
    const content = h('section', { class: 'content' });
    clear(app).appendChild(h('div', { class: 'shell' },
      h('aside', { class: 'nav', 'aria-label': 'Navigation' },
        h('div', { class: 'brand' }, h('div', { class: 'logo' }, icon('home')), h('div', null, 'Home RMS', h('small', { text: 'Web console' }))),
        h('div', { class: 'section', text: 'Navigation' }),
        nav.map(navItem),
        h('div', { class: 'foot' },
          h('div', { class: 'hub' }, h('span', { class: 'dot on' }), h('span', { class: 'ellipsis hub-name', text: hubLabel() })),
          h('div', { class: 'ellipsis faint mono hub-operator', text: state.overview ? state.overview.operator : '' }),
          h('div', { class: 'row' }, themeToggle(), langToggle()))),
      h('main', { class: 'main' },
        h('header', { class: 'topbar' },
          h('div', { class: 'head-text' },
            h('a', { class: 'logo only-mobile', href: '#/home', 'aria-label': 'Home' }, icon('home')),
            h('div', null, h('h1', { text: title, dir: 'auto' }), sub ? h('div', { class: 'sub', text: sub }) : null)),
          h('div', { class: 'tools only-mobile' }, themeToggle('small'), langToggle('small')),
          actions ? h('div', { class: 'actions' }, actions) : null),
        content),
      h('nav', { class: 'tabbar', 'aria-label': 'Navigation' },
        mobileNav.map(([v, label, ic]) => h('a', { href: '#/' + v, class: isActive(v) ? 'active' : '', 'aria-current': isActive(v) ? 'page' : null }, icon(ic), h('span', { text: label }))))));
    return content;
  }
  function hubLabel() { return state.overview ? `Hub ${state.overview.hub.machine}:${state.overview.hub.port}` : 'Central Hub'; }
  /** The rail footer is drawn before the first overview arrives; fill in the hub name once it does. */
  function refreshHubLabel() {
    const n = document.querySelector('.nav .hub-name');
    if (n) n.textContent = tr(hubLabel());
    const o = document.querySelector('.nav .hub-operator');
    if (o && state.overview) o.textContent = state.overview.operator;
  }

  function route() {
    if (!state.authed) return renderSignIn();
    runCleanups();
    if (!state.overview) api('/api/v2/overview').then(o => { state.overview = o; refreshHubLabel(); }).catch(() => { /* shown by the view */ });
    const r = parseRoute();
    document.body.classList.toggle('in-session', r.view === 's');
    if (r.view === 'devices' || r.view === 'endpoints') return viewEndpoints();
    if (r.view === 's' && r.id) return viewSession(r.id);
    if (r.view === 'e' && r.id) return r.tab === 'screen' ? location.replace(`#/s/${encodeURIComponent(r.id)}`) : viewEndpoint(r.id, r.tab || 'telemetry');
    if (r.view === 'overview') return viewOverview();
    if (r.view === 'deploy') return viewDeploy();
    if (r.view === 'settings') return viewSettings();
    return viewHome();
  }
  window.addEventListener('hashchange', route);

  function errorBox(e) { return h('div', { class: 'error-box', text: e.message || String(e) }); }
  function meter(pct) {
    const v = Math.max(0, Math.min(100, Number(pct) || 0));
    return h('div', { class: 'meter' + (v >= 90 ? ' hot' : v >= 75 ? ' warm' : '') }, h('i', { style: { width: v + '%' } }));
  }
  function statusDot(e) { return h('span', { class: 'dot' + (e.connected ? ' conn' : e.online ? ' on' : ''), title: e.online ? 'Online' : 'Offline' }); }
  function osBadge(e) {
    return h('span', { class: 'badge ' + (e.osFamily === 'linux' ? 'warn' : e.osFamily === 'windows' ? 'accent' : ''), text: e.os || e.kind });
  }

  // ---------------- Power actions ----------------
  const POWER = {
    wake: { label: 'Wake', icon: 'wake', danger: false },
    restart: { label: 'Restart', icon: 'restart', danger: true },
    shutdown: { label: 'Shut down', icon: 'power', danger: true },
    sleep: { label: 'Sleep', icon: 'sleep', danger: true },
    lock: { label: 'Lock', icon: 'lock', danger: false },
    logoff: { label: 'Sign out user', icon: 'logoff', danger: true },
    cancel: { label: 'Cancel shutdown', icon: 'cancel', danger: false },
  };
  async function power(e, action) {
    const p = POWER[action];
    if (p.danger && !(await dialog({ title: `${p.label}: ${e.name}?`, message: `This sends "${p.label}" to ${e.name} (${e.address}) right away.`, confirm: p.label, danger: true })))
      return;
    try {
      const r = await api(ep(e.id) + '/power', { method: 'POST', body: { action } });
      toast(`${e.name}: ${r.message || p.label + ' sent.'}`, 'ok');
    } catch (err) { toast(`${e.name}: ${err.message}`, 'err'); }
  }
  function powerButtons(e, which, small = true) {
    return (e.caps.power || []).filter(a => which.includes(a)).map(a =>
      btn(small ? '' : POWER[a].label, () => power(e, a), { icon: POWER[a].icon, cls: (small ? 'small icon ' : '') + (POWER[a].danger ? 'danger' : ''), title: POWER[a].label }));
  }

  // ---------------- Overview ----------------
  async function viewOverview() {
    const content = layout('Fleet', 'Fleet status, live load and alerts');
    const body = h('div', { class: 'stack' }, h('div', { class: 'muted', text: 'Loading…' }));
    content.appendChild(body);

    const render = async () => {
      let o;
      try { o = await api('/api/v2/overview'); state.overview = o; refreshHubLabel(); }
      catch (e) { clear(body).appendChild(errorBox(e)); return; }
      const stat = (label, ic, tone, value, extra) => h('div', { class: 'panel stat' },
        h('div', { class: 'top' }, h('div', { class: 'label', text: label }), h('span', { class: 'tile ' + tone }, icon(ic))),
        h('div', { class: 'value' }, value), extra || null);
      const alerts = o.alerts.items;
      const sevClass = s => (s === 'CRITICAL' ? 'err' : s === 'WARNING' ? 'warn' : 'info');
      clear(body).append(
        h('div', { class: 'stats' },
          stat('Endpoints online', 'pulse', '', [String(o.endpoints.online), h('small', { text: ` / ${o.endpoints.total}` })]),
          stat('Offline', 'offline', o.endpoints.offline ? 'warn' : 'dim', String(o.endpoints.offline)),
          stat('Agents', 'server', 'violet', [String(o.endpoints.agents), h('small', { text: o.endpoints.linux ? ` (${o.endpoints.linux} Linux)` : '' })]),
          stat('Fleet CPU', 'cpu', 'info', [`${o.fleet.cpu}`, h('small', { text: '%' })], meter(o.fleet.cpu)),
          stat('Fleet RAM', 'memory', 'violet', [`${o.fleet.ram}`, h('small', { text: '%' })], meter(o.fleet.ram)),
          stat('Unread alerts', 'bell', o.alerts.unread ? 'err' : 'dim', String(o.alerts.unread))),
        h('div', { class: 'cols' },
          h('div', { class: 'panel' },
            h('div', { class: 'head' }, icon('bell'), h('h2', { class: 'grow', text: 'Alerts' }),
              alerts.length ? btn('Acknowledge all', async () => {
                try { await api('/api/v2/alerts/ack', { method: 'POST', body: {} }); render(); } catch (e) { toast(e.message, 'err'); }
              }, { cls: 'small' }) : null),
            h('div', { class: 'body flush' }, alerts.length === 0
              ? h('div', { class: 'empty', text: 'No alerts. All quiet.' })
              : alerts.map(a => h('div', { class: 'alert-item' + (a.acknowledged ? ' read' : '') },
                h('span', { class: 'sev ' + sevClass(a.severity) }),
                h('div', { class: 'grow' },
                  h('div', { class: 't' }, h('strong', { text: a.title, dir: 'auto' }), h('span', { class: 'badge ' + (sevClass(a.severity) === 'info' ? 'accent' : sevClass(a.severity)), text: a.severity })),
                  h('div', { class: 'd' }, h('span', { text: a.endpoint, dir: 'auto' }), ' · ', h('span', { text: a.detail, dir: 'auto' }))),
                h('span', { class: 'when nowrap', text: fmtAgo(a.time) }))))),
          h('div', { class: 'panel' },
            h('div', { class: 'head' }, icon('cpu'), h('h2', { text: 'Busiest endpoints' })),
            h('div', { class: 'body flush' }, o.fleet.hottest.length === 0
              ? h('div', { class: 'empty', text: 'No live telemetry yet. Agents stream CPU / RAM while they are online and paired.' })
              : h('div', { class: 'result-list' }, o.fleet.hottest.map((x, i) => h('div', { class: 'item' },
                h('span', { class: 'rank', text: String(i + 1) }),
                h('a', { class: 'grow ellipsis', href: `#/e/${encodeURIComponent(x.id)}/telemetry`, text: x.name, dir: 'auto' }),
                h('div', { class: 'load' },
                  h('span', { class: 'mono muted nowrap', text: `CPU ${x.cpu}% · RAM ${x.ram}%` }),
                  meter(Math.max(x.cpu, x.ram))))))))));
    };
    await render();
    every(5000, render);
  }

  // ---------------- Endpoints ----------------
  async function loadEndpoints() {
    const r = await api('/api/v2/endpoints');
    state.endpoints = r.endpoints;
    return r.endpoints;
  }

  async function viewEndpoints() {
    const scan = btn('Scan / probe', async () => {
      try { await api('/api/v2/endpoints-scan', { method: 'POST', body: {} }); toast('Probing the fleet…', 'ok'); setTimeout(render, 2500); }
      catch (e) { toast(e.message, 'err'); }
    }, { icon: 'refresh' });
    const content = layout('Devices', 'Saved endpoints of this Controller', scan);
    const filter = h('input', { class: 'input grow', placeholder: 'Filter by name, address or OS…', value: state.epFilter.text, 'aria-label': 'Filter endpoints' });
    const chips = h('div', { class: 'chips' });
    const grid = h('div', { class: 'grid' });
    content.append(h('div', { class: 'row' }, filter, chips), grid);

    const CHIPS = [['all', 'All'], ['online', 'Online'], ['windows', 'Windows'], ['linux', 'Linux'], ['other', 'Other']];
    const drawChips = () => {
      clear(chips).append(...CHIPS.map(([k, label]) => h('button', {
        type: 'button', class: 'chip' + (state.epFilter.chip === k ? ' on' : ''), text: label,
        onclick: () => { state.epFilter.chip = k; drawChips(); draw(); },
      })));
    };
    const match = e => {
      const c = state.epFilter.chip;
      if (c === 'online' && !e.online) return false;
      if ((c === 'windows' || c === 'linux' || c === 'other') && e.osFamily !== c) return false;
      const q = state.epFilter.text.trim().toLowerCase();
      return !q || [e.name, e.address, e.os, e.mode].some(v => String(v || '').toLowerCase().includes(q));
    };
    const card = e => h('div', { class: 'panel ep lift' + (e.online ? '' : ' off') },
      h('div', { class: 'title' },
        h('span', { class: 'tile ' + (e.online ? (e.osFamily === 'linux' ? 'warn' : e.osFamily === 'windows' ? '' : 'info') : 'dim') },
          icon(e.osFamily === 'linux' ? 'linux' : e.osFamily === 'windows' ? 'windows' : e.kind === 'WebService' ? 'globe' : 'server'), statusDot(e)),
        h('div', { class: 'grow' },
          h('a', { class: 'ellipsis', href: `#/e/${encodeURIComponent(e.id)}/${e.isAgent ? 'telemetry' : 'shell'}`, text: e.name, title: e.name, dir: 'auto' }),
          h('div', { class: 'mono faint ellipsis', text: e.address })),
        osBadge(e)),
      h('div', { class: 'meta' },
        h('span', null, e.mode, ' · ', e.online ? (e.connected ? 'connected' : 'online') : 'offline', ' · ', 'Last seen', ' ', fmtAgo(e.lastSeen))),
      e.isAgent ? h('div', { class: 'bars' },
        h('div', null, h('div', { class: 'k' }, h('span', { text: 'CPU' }), h('b', { text: e.online ? e.cpu + '%' : '--' })), meter(e.online ? e.cpu : 0)),
        h('div', null, h('div', { class: 'k' }, h('span', { text: 'RAM' }), h('b', { text: e.online ? e.ram + '%' : '--' })), meter(e.online ? e.ram : 0))) : null,
      h('div', { class: 'actions' },
        connectButton(e, 'small'),
        favButton(e),
        h('span', { class: 'grow' }),
        powerButtons(e, ['wake', 'restart', 'shutdown', 'sleep', 'lock'], true)));
    const draw = () => {
      const list = state.endpoints.filter(match);
      clear(grid).append(...(list.length ? list.map(card)
        : [h('div', { class: 'panel empty', text: state.endpoints.length ? 'No endpoint matches the filter.' : 'No endpoints saved yet. Add them in the Controller or run Scan LAN there.' })]));
    };
    const render = async () => {
      try { await loadEndpoints(); draw(); }
      catch (e) { clear(grid).appendChild(errorBox(e)); }
    };
    filter.addEventListener('input', () => { state.epFilter.text = filter.value; draw(); });
    drawChips();
    await render();
    every(5000, render);
  }

  // ---------------- Endpoint detail ----------------
  const TABS = [
    ['telemetry', 'Overview', c => c.telemetry, 'pulse'],
    ['shell', 'Shell', c => c.shell, 'terminal'],
    ['files', 'Files', c => c.files, 'folder'],
    ['services', 'Services', c => c.services, 'server'],
    ['tasks', 'Scheduled tasks', c => c.tasks, 'clock'],
    ['inventory', 'Processes & apps', c => c.inventory, 'cpu'],
    ['screen', 'Remote view', c => c.screen, 'monitor'],
  ];

  async function viewEndpoint(id, tab) {
    let e;
    try { e = (await api(ep(id))).endpoint; }
    catch (err) { layout('Endpoint', '').appendChild(errorBox(err)); return; }
    const tabs = TABS.filter(([, , cap]) => cap(e.caps));
    if (!tabs.some(([t]) => t === tab) && tabs.length) tab = tabs[0][0];

    const actions = h('div', { class: 'row' },
      e.caps.screen ? connectButton(e, 'small') : null,
      favButton(e),
      powerButtons(e, ['wake', 'restart', 'shutdown', 'sleep', 'lock', 'logoff', 'cancel'], false).map(b => { b.classList.add('small'); return b; }),
      e.caps.upgradeAll ? btn('Update all apps', () => upgradeAll(e), { cls: 'small', icon: 'deploy' }) : null);
    const content = layout(e.name, `${e.address} · ${e.os} · ${e.mode} · ${tr(e.online ? 'online' : 'offline')}`, actions);
    content.appendChild(h('nav', { class: 'tabs', 'aria-label': 'Sections' }, tabs.map(([t, label, , ic]) =>
      h('a', { href: t === 'screen' ? `#/s/${encodeURIComponent(e.id)}` : `#/e/${encodeURIComponent(e.id)}/${t}`, class: t === tab ? 'active' : '', 'aria-current': t === tab ? 'page' : null }, icon(ic), h('span', { text: label })))));
    const body = h('div', { class: 'stack' });
    content.appendChild(body);
    if (!e.online) body.appendChild(h('div', { class: 'note', text: 'This endpoint looks offline; requests may time out.' }));
    addRecentIfDirect(e);
    const views = { telemetry: tabTelemetry, shell: tabShell, files: tabFiles, services: tabServices, tasks: tabTasks, inventory: tabInventory };
    if (views[tab]) await views[tab](e, body);
    else body.appendChild(h('div', { class: 'panel empty', text: 'Nothing to manage on this endpoint type from the web console.' }));
  }

  async function upgradeAll(e) {
    // TODO(UpgradeAll): becomes live when the Controller wires HubConsoleServices.UpgradeAll (caps.upgradeAll).
    if (!(await dialog({ title: `Update all apps on ${e.name}?`, message: 'Runs "winget upgrade --all" on the endpoint.', confirm: 'Update all' }))) return;
    try { const r = await api(ep(e.id) + '/upgrade-all', { method: 'POST', body: {} }); toast(r.message || 'Update All finished.', 'ok'); }
    catch (err) { toast(err.message, 'err'); }
  }

  // ---- telemetry ----
  function sparkline(values, max) {
    const ns = 'http://www.w3.org/2000/svg';
    const svg = document.createElementNS(ns, 'svg');
    svg.setAttribute('viewBox', '0 0 100 40');
    svg.setAttribute('preserveAspectRatio', 'none');
    svg.setAttribute('class', 'chart');
    svg.setAttribute('aria-hidden', 'true');
    const vals = (values || []).slice(-120);
    if (vals.length > 1) {
      const top = max || Math.max(1, ...vals);
      const pts = vals.map((v, i) => `${(i / (vals.length - 1)) * 100},${40 - Math.min(1, v / top) * 38 - 1}`);
      const area = document.createElementNS(ns, 'path');
      area.setAttribute('d', `M0,40 L${pts.join(' L')} L100,40 Z`);
      const line = document.createElementNS(ns, 'polyline');
      line.setAttribute('points', pts.join(' '));
      svg.append(area, line);
    }
    return svg;
  }

  async function tabTelemetry(e, body) {
    const sparks = h('div', { class: 'spark-grid' });
    const info = h('div', { class: 'panel' }, h('div', { class: 'head' }, icon('shield'), h('h2', { text: 'Agent' })), h('div', { class: 'body muted', text: 'Loading…' }));
    const statusText = h('span');
    const liveDot = h('span', { class: 'dot' });
    const status = h('div', { class: 'status-line' }, liveDot, statusText);
    body.append(status, sparks, info);
    const card = (label, ic, tone, value, series, max) => h('div', { class: 'panel spark ' + tone },
      h('div', { class: 'top' }, h('span', { class: 'muted', text: label }), h('span', { class: 'tile ' + ({ violet: 'violet', sky: 'info', amber: 'warn' }[tone] || '') }, icon(ic))),
      h('div', { class: 'v' + (value.length > 8 ? ' long' : ''), text: value }), sparkline(series, max));
    const render = async () => {
      try {
        const t = await api(ep(e.id) + '/telemetry');
        if (!t.live && !(t.cpu && t.cpu.length)) {
          statusText.textContent = tr(t.status || 'No live telemetry.');
          liveDot.className = 'dot';
          clear(sparks);
          return;
        }
        const last = a => (a && a.length ? a[a.length - 1] : 0);
        liveDot.className = 'dot on';
        statusText.textContent = tr(`${t.status || 'Live'} · uptime ${fmtUptime(t.uptime)} · ${t.processes || '--'} processes · refreshed ${new Date().toLocaleTimeString()}`);
        clear(sparks).append(
          card('CPU', 'cpu', '', `${last(t.cpu).toFixed(0)}%`, t.cpu, 100),
          card('Memory', 'memory', 'violet', `${last(t.ram).toFixed(0)}%`, t.ram, 100),
          card('Disk (fullest)', 'disk', 'amber', `${last(t.disk).toFixed(0)}%`, t.disk, 100),
          card('Network', 'network', 'sky', `${fmtRate(t.rx)} in · ${fmtRate(t.tx)} out`, t.net, 0));
      } catch (err) { statusText.textContent = tr(err.message); liveDot.className = 'dot'; }
    };
    await render();
    every(3000, render);
    try {
      const i = await api(ep(e.id) + '/info');
      clear(info.lastChild).classList.remove('muted');
      info.lastChild.appendChild(h('dl', { class: 'kv' },
        [['Machine', i.machineName], ['User', i.user], ['OS', i.osVersion], ['Agent', i.agentVersion], ['Screen', `${i.screen}${i.monitors > 1 ? ` (${i.monitors} monitors)` : ''}`]]
          .map(([k, v]) => [h('dt', { text: k }), h('dd', { text: v || '--' })])));
    } catch (err) { clear(info.lastChild).appendChild(errorBox(err)); }
  }

  // ---- shell ----
  const QUICK = {
    PowerShell: ['hostname', 'Get-ComputerInfo | Select-Object CsName, OsName, OsVersion, OsUptime', 'Get-Process | Sort-Object CPU -Descending | Select-Object -First 10 Name, Id, CPU, WS', 'ipconfig /all', 'Get-Volume'],
    bash: ['hostname; uptime', 'df -h', 'free -h', 'ps aux --sort=-%cpu | head -n 12', 'ip -br addr', 'journalctl -p err -b --no-pager -n 40'],
    ssh: ['uptime', 'df -h', 'free -m'],
  };
  async function tabShell(e, body) {
    const shellName = e.caps.shellName;
    const cmd = h('textarea', { class: 'input', rows: 5, spellcheck: 'false', placeholder: `${shellName} command or script (Ctrl+Enter to run)`, 'aria-label': 'Command' });
    const out = h('pre', { class: 'out', text: 'Ready.' });
    const meta = h('span', { class: 'muted' });
    const run = btn('Run', async () => {
      const command = cmd.value;
      if (!command.trim()) return;
      run.disabled = true;
      meta.textContent = tr('Running…');
      state.shellHistory = [command, ...state.shellHistory.filter(c => c !== command)].slice(0, 15);
      drawHistory();
      const started = performance.now();
      try {
        const r = await fetch(ep(e.id) + '/shell', {
          method: 'POST', headers: { 'Content-Type': 'application/json', [CSRF]: '1' }, body: JSON.stringify({ command }),
        });
        if (r.status === 401) return onSignedOut();
        const d = await r.json().catch(() => ({}));
        const secs = ((performance.now() - started) / 1000).toFixed(1);
        if (!r.ok && d.code) { out.textContent = tr(d.error || 'Failed.'); meta.textContent = tr(`Error · ${secs}s`); return; }
        out.textContent = d.output || tr('(no output)');
        meta.textContent = tr(`${d.shell || shellName} · ${d.exitCode === null || d.exitCode === undefined ? '' : 'exit ' + d.exitCode + ' · '}${secs}s${d.truncated ? ' · output truncated' : ''}`);
        meta.className = d.ok ? 'badge ok' : 'badge err';
      } catch (err) { out.textContent = tr(err.message); meta.textContent = tr('Error'); }
      finally { run.disabled = false; }
    }, { cls: 'primary', icon: 'play' });
    cmd.addEventListener('keydown', ev => { if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) { ev.preventDefault(); run.click(); } });
    const history = h('div', { class: 'chips' });
    const drawHistory = () => clear(history).append(...(state.shellHistory.length ? state.shellHistory.map(c =>
      h('button', { type: 'button', class: 'chip mono', text: c.length > 40 ? c.slice(0, 40) + '…' : c, title: c, onclick: () => { cmd.value = c; cmd.focus(); } }))
      : [h('span', { class: 'faint', text: 'Commands you run appear here.' })]));
    const quick = (QUICK[shellName] || []).map(q => h('button', { type: 'button', class: 'chip mono', text: q, onclick: () => { cmd.value = q; run.click(); } }));
    body.append(
      h('div', { class: 'panel' },
        h('div', { class: 'head' }, icon('terminal'), h('h2', { class: 'grow', text: `Run a ${shellName} command` }), h('span', { class: 'badge', text: shellName })),
        h('div', { class: 'body stack' },
          cmd,
          h('div', { class: 'row spread' }, h('span', { class: 'faint', text: 'Ctrl+Enter' }), run),
          quick.length ? h('div', { class: 'stack gap-s' }, h('div', { class: 'section-title', text: 'Quick commands' }), h('div', { class: 'chips' }, quick)) : null,
          h('div', { class: 'stack gap-s' }, h('div', { class: 'section-title', text: 'Recent' }), history))),
      h('div', { class: 'panel terminal' },
        h('div', { class: 'head' }, h('span', { class: 'lights', 'aria-hidden': 'true' }, h('i'), h('i'), h('i')), h('span', { class: 'grow faint', text: 'Output' }), meta),
        out));
    drawHistory();
    cmd.focus();
  }

  // ---- files ----
  async function tabFiles(e, body) {
    let linux = e.isLinux;
    let cwd = '';
    const drives = h('select', { class: 'input', 'aria-label': 'Drive' });
    const pathBox = h('input', { class: 'input grow mono', 'aria-label': 'Path' });
    const listEl = h('div', { class: 'table-wrap' });
    const info = h('span', { class: 'muted' });
    const transfers = h('div', { class: 'stack' });
    const fileInput = h('input', { type: 'file', multiple: true, class: 'hidden' });
    const sep = () => (linux ? '/' : '\\');
    const join = (dir, name) => (dir.endsWith(sep()) ? dir + name : dir + sep() + name);

    const nav = async path => {
      if (!path) return;
      info.textContent = tr('Loading…');
      try {
        const r = await api(`${ep(e.id)}/files/list?path=${encodeURIComponent(path)}`);
        linux = r.linux;
        cwd = r.path;
        pathBox.value = r.path;
        info.textContent = tr(`${r.entries.filter(x => x.dir).length} folders · ${r.entries.filter(x => !x.dir).length} files${r.truncated ? ' · truncated' : ''}`);
        draw(r);
      } catch (err) { info.textContent = tr(''); clear(listEl).appendChild(errorBox(err)); }
    };

    const draw = r => {
      const rows = [];
      if (r.parent) rows.push(h('tr', null, h('td', { colspan: 4 }, h('span', { class: 'link row nowrap', onclick: () => nav(r.parent) }, icon('up'), '..'))));
      for (const f of r.entries) {
        const dl = `${ep(e.id)}/files/download?path=${encodeURIComponent(f.path)}`;
        rows.push(h('tr', null,
          h('td', null, h('span', { class: 'link row nowrap', onclick: () => (f.dir ? nav(f.path) : null) },
            icon(f.dir ? 'folder' : 'file'), h('span', { class: 'ellipsis', text: f.name + (f.link ? '  →' : '') }))),
          h('td', { class: 'num muted', text: f.dir ? '' : fmtBytes(f.size) }),
          h('td', { class: 'muted nowrap', text: fmtDate(f.modified) }),
          h('td', { class: 'actions' },
            f.dir ? null : h('a', { class: 'btn small', href: dl, download: f.name, title: 'Download' }, icon('download')),
            btn('Rename', () => rename(f), { cls: 'small' }),
            btn('Delete', () => remove(f), { cls: 'small danger' }))));
      }
      clear(listEl).appendChild(rows.length
        ? h('table', { class: 'data' }, h('thead', null, h('tr', null, h('th', { text: 'Name' }), h('th', { class: 'num', text: 'Size' }), h('th', { text: 'Modified' }), h('th'))), h('tbody', null, rows))
        : h('div', { class: 'empty', text: 'This folder is empty.' }));
    };

    const post = async (path, payload, okText) => {
      try { const r = await api(ep(e.id) + path, { method: 'POST', body: payload }); toast(r.message || okText, 'ok'); await nav(cwd); }
      catch (err) { toast(err.message, 'err'); }
    };
    const rename = async f => {
      const name = await dialog({ title: `Rename "${f.name}"`, input: f.name, confirm: 'Rename' });
      if (name && name !== f.name) await post('/files/rename', { path: f.path, newName: name }, 'Renamed.');
    };
    const remove = async f => {
      const ok = await dialog({ title: `Delete "${f.name}"?`, message: f.dir ? 'The folder and everything inside it will be deleted.' : 'The file will be deleted.', confirm: 'Delete', danger: true });
      if (ok) await post('/files/delete', { path: f.path, recursive: f.dir }, 'Deleted.');
    };
    const mkdir = async () => {
      if (!cwd) return;
      const name = await dialog({ title: 'New folder', input: 'New folder', confirm: 'Create' });
      if (name) await post('/files/mkdir', { dir: cwd, name }, 'Folder created.');
    };

    const upload = file => new Promise(resolve => {
      const bar = h('i', { style: { width: '0%' } });
      const label = h('span', { class: 'muted', text: 'Starting…' });
      const row = h('div', { class: 'panel body row nowrap' }, icon('upload'), h('span', { class: 'grow ellipsis', text: file.name }), h('div', { class: 'progress' }, bar), label);
      transfers.prepend(row);
      const xhr = new XMLHttpRequest();
      const qs = `dir=${encodeURIComponent(cwd)}&name=${encodeURIComponent(file.name)}&overwrite=0`;
      xhr.open('POST', `${ep(e.id)}/files/upload?${qs}`);
      xhr.setRequestHeader(CSRF, '1');
      xhr.setRequestHeader('Content-Type', 'application/octet-stream');
      xhr.upload.onprogress = ev => {
        if (ev.lengthComputable) { const p = (ev.loaded / ev.total) * 100; bar.style.width = p + '%'; label.textContent = tr(`${p.toFixed(0)}% of ${fmtBytes(ev.total)}`); }
      };
      xhr.onload = () => {
        let d = {};
        try { d = JSON.parse(xhr.responseText); } catch { /* not JSON */ }
        const ok = xhr.status === 200 && d.ok !== false;
        bar.parentElement.classList.add(ok ? 'ok' : 'err');
        bar.style.width = '100%';
        label.textContent = tr(ok ? 'Uploaded' : (d.error || `Failed (HTTP ${xhr.status})`));
        resolve(ok);
      };
      xhr.onerror = () => { bar.parentElement.classList.add('err'); label.textContent = tr('Network error'); resolve(false); };
      xhr.send(file);
    });
    fileInput.addEventListener('change', async () => {
      const files = [...fileInput.files];
      fileInput.value = '';
      for (const f of files) {
        if (f.size > 2 * 1024 * 1024 * 1024) { toast(`${f.name}: uploads are limited to 2 GB.`, 'err'); continue; }
        await upload(f);
      }
      await nav(cwd);
    });

    pathBox.addEventListener('keydown', ev => { if (ev.key === 'Enter') nav(pathBox.value.trim()); });
    drives.addEventListener('change', () => nav(drives.value));
    body.append(
      h('div', { class: 'panel' },
        h('div', { class: 'head' }, drives, pathBox, btn('Go', () => nav(pathBox.value.trim()), { cls: 'small' }),
          btn('', () => nav(cwd), { icon: 'refresh', cls: 'small icon', title: 'Refresh' }),
          btn('New folder', mkdir, { cls: 'small', icon: 'folder' }),
          btn('Upload', () => fileInput.click(), { cls: 'small primary', icon: 'upload' }), fileInput),
        h('div', { class: 'body flush' }, listEl),
        h('div', { class: 'body row spread' }, info, h('span', { class: 'faint', text: 'Downloads stream through the hub · uploads up to 2 GB' }))),
      transfers);

    try {
      const d = await api(ep(e.id) + '/files/drives');
      linux = d.linux;
      for (const x of d.drives) drives.appendChild(h('option', { value: x.name, text: x.total ? `${x.name}  (${fmtBytes(x.free)} free)` : x.name }));
      const start = d.drives.find(x => x.name === '/') || d.drives[0];
      if (start) await nav(start.name); else clear(listEl).appendChild(h('div', { class: 'empty', text: 'No drives reported.' }));
    } catch (err) { clear(listEl).appendChild(errorBox(err)); }
  }

  // ---- generic table views (services / tasks / processes / apps) ----
  function tableView({ columns, rows, actions, filterPlaceholder, empty, onRefresh, countText }) {
    const filter = h('input', { class: 'input grow', placeholder: filterPlaceholder || 'Filter…', 'aria-label': 'Filter' });
    const wrap = h('div', { class: 'table-wrap' });
    const count = h('span', { class: 'muted' });
    const draw = () => {
      const q = filter.value.trim().toLowerCase();
      const list = q ? rows.filter(r => columns.some(([k]) => String(r[k] ?? '').toLowerCase().includes(q))) : rows;
      count.textContent = tr(countText ? countText(list, rows) : `${list.length} of ${rows.length}`);
      const shown = list.slice(0, 1500);
      clear(wrap).appendChild(shown.length ? h('table', { class: 'data' },
        h('thead', null, h('tr', null, columns.map(([, label, cls]) => h('th', { class: cls || '', text: label })), actions ? h('th') : null)),
        h('tbody', null, shown.map(r => h('tr', null,
          columns.map(([k, , cls, fmt]) => h('td', { class: cls || '' }, fmt ? fmt(r[k], r) : String(r[k] ?? ''))),
          actions ? h('td', { class: 'actions' }, actions(r)) : null))))
        : h('div', { class: 'empty', text: rows.length ? 'Nothing matches the filter.' : (empty || 'Nothing to show.') }));
    };
    filter.addEventListener('input', draw);
    draw();
    return h('div', { class: 'panel' },
      h('div', { class: 'head' }, filter, count, onRefresh ? btn('', onRefresh, { icon: 'refresh', cls: 'small icon', title: 'Refresh' }) : null),
      h('div', { class: 'body flush' }, wrap));
  }
  function stateBadge(v) {
    const s = String(v || '');
    const cls = /^(Running|Ready|Succeeded)$/i.test(s) ? 'ok' : /Failed|Disabled/i.test(s) ? 'err' : /Pending|Inactive|Read-only/i.test(s) ? 'warn' : '';
    return h('span', { class: 'badge ' + cls, text: s || '--' });
  }

  async function tabServices(e, body) {
    const load = async () => {
      clear(body).appendChild(h('div', { class: 'muted', text: 'Loading services…' }));
      let r;
      try { r = await api(ep(e.id) + '/services'); } catch (err) { clear(body).appendChild(errorBox(err)); return; }
      const act = async (row, action) => {
        if (action !== 'start' && !(await dialog({ title: `${action === 'stop' ? 'Stop' : 'Restart'} ${row.Name}?`, message: `On ${e.name}.`, confirm: action === 'stop' ? 'Stop' : 'Restart', danger: true }))) return;
        try { const x = await api(`${ep(e.id)}/services/${action}`, { method: 'POST', body: { name: row.Name } }); toast(x.message || 'Done.', 'ok'); load(); }
        catch (err) { toast(err.message, 'err'); }
      };
      clear(body).append(
        r.elevated ? null : h('div', { class: 'note', text: 'The agent is not running elevated (administrator / root); starting or stopping services may be refused.' }),
        tableView({
          rows: r.rows,
          columns: [['Name', 'Name', 'mono'], ['DisplayName', 'Display name'], ['State', 'State', '', stateBadge], ['StartMode', 'Startup']],
          filterPlaceholder: 'Filter services…',
          countText: (list, all) => `${list.length} of ${all.length} · ${all.filter(x => x.State === 'Running').length} running`,
          actions: row => [
            btn('Start', () => act(row, 'start'), { cls: 'small', disabled: row.State === 'Running' }),
            btn('Stop', () => act(row, 'stop'), { cls: 'small danger', disabled: row.State !== 'Running' }),
            btn('Restart', () => act(row, 'restart'), { cls: 'small' })],
          onRefresh: load,
        }));
    };
    await load();
  }

  async function tabTasks(e, body) {
    const load = async () => {
      clear(body).appendChild(h('div', { class: 'muted', text: 'Loading scheduled tasks…' }));
      let r;
      try { r = await api(ep(e.id) + '/tasks'); } catch (err) { clear(body).appendChild(errorBox(err)); return; }
      const target = row => (row.TaskPath || '') + (row.TaskName || '');
      const act = async (row, action) => {
        if (action === 'disable' && !(await dialog({ title: `Disable ${row.TaskName}?`, message: `On ${e.name}.`, confirm: 'Disable', danger: true }))) return;
        try { const x = await api(`${ep(e.id)}/tasks/${action}`, { method: 'POST', body: { name: target(row) } }); toast(x.message || 'Done.', 'ok'); load(); }
        catch (err) { toast(err.message, 'err'); }
      };
      const cols = [['TaskName', 'Task', '', (v, row) => h('div', null, h('div', { text: v }), h('div', { class: 'faint mono', text: row.TaskPath || '' }))], ['State', 'State', '', stateBadge]];
      if (r.columns.includes('Type')) cols.unshift(['Type', 'Type']);
      if (r.columns.includes('Schedule')) cols.push(['Schedule', 'Schedule', 'mono']);
      if (r.columns.includes('NextRun')) cols.push(['NextRun', 'Next run', 'nowrap']);
      if (r.columns.includes('Command')) cols.push(['Command', 'Command', 'mono']);
      clear(body).appendChild(tableView({
        rows: r.rows,
        columns: cols,
        filterPlaceholder: 'Filter tasks…',
        countText: (list, all) => `${list.length} of ${all.length} · ${all.filter(x => x.State === 'Disabled').length} disabled`,
        actions: row => row.ReadOnly === 'Yes'
          ? h('span', { class: 'faint', text: 'read-only (cron)', title: 'Edit cron entries on the device (crontab -e).' })
          : [btn('Run', () => act(row, 'run'), { cls: 'small' }),
            btn('Enable', () => act(row, 'enable'), { cls: 'small', disabled: row.State !== 'Disabled' }),
            btn('Disable', () => act(row, 'disable'), { cls: 'small danger', disabled: row.State === 'Disabled' })],
        onRefresh: load,
      }));
    };
    await load();
  }

  async function tabInventory(e, body) {
    const load = async () => {
      clear(body).appendChild(h('div', { class: 'muted', text: 'Collecting inventory…' }));
      let r;
      try { r = await api(ep(e.id) + '/inventory'); } catch (err) { clear(body).appendChild(errorBox(err)); return; }
      const kill = async p => {
        if (!(await dialog({ title: `End ${p.name} (PID ${p.pid})?`, message: `On ${e.name}. Unsaved work in that program is lost.`, confirm: 'End process', danger: true }))) return;
        try { const x = await api(ep(e.id) + '/processes/kill', { method: 'POST', body: { pid: p.pid } }); toast(x.message || 'Process ended.', 'ok'); load(); }
        catch (err) { toast(err.message, 'err'); }
      };
      const hw = r.hardware;
      clear(body).append(
        h('div', { class: 'panel' }, h('div', { class: 'head' }, h('h2', { text: 'Hardware' })),
          h('div', { class: 'body' }, h('dl', { class: 'kv' },
            [['CPU', `${hw.cpu}${hw.cores ? ` (${hw.cores} logical cores)` : ''}`], ['Memory', fmtBytes(hw.ramBytes)], ['GPU', hw.gpu],
              ['Disks', (hw.disks || []).map(d => `${d.name} ${fmtBytes(d.free)} free of ${fmtBytes(d.total)}`).join(' · ')]]
              .map(([k, v]) => [h('dt', { text: k }), h('dd', { text: v || '--' })])))),
        h('h3', { class: 'muted', text: `Processes (${r.processes.length})` }),
        tableView({
          rows: r.processes, filterPlaceholder: 'Filter processes…',
          columns: [['name', 'Name'], ['pid', 'PID', 'num mono'], ['memory', 'Memory', 'num', v => fmtBytes(v)]],
          actions: p => btn('End', () => kill(p), { cls: 'small danger' }),
          onRefresh: load,
        }),
        h('h3', { class: 'muted', text: `Installed apps (${r.apps.length})` }),
        tableView({ rows: r.apps, filterPlaceholder: 'Filter apps…', columns: [['name', 'Name'], ['version', 'Version', 'mono'], ['publisher', 'Publisher']] }));
    };
    await load();
  }

  // ---------------- Connect helpers (home, devices, remote view) ----------------
  /** Where "Connect" goes: the full-window remote view when the agent can show its screen, else the best tool. */
  function connectTarget(e) {
    const id = encodeURIComponent(e.id);
    if (e.caps.screen) return `#/s/${id}`;
    if (e.caps.shell) return `#/e/${id}/shell`;
    return `#/e/${id}/telemetry`;
  }
  function connect(e) { addRecent(e.id); location.hash = connectTarget(e); }
  function addRecentIfDirect(e) { addRecent(e.id); }
  function flipIcon(b) { const svg = b.querySelector('svg'); if (svg) svg.classList.add('flip-rtl'); return b; }
  function connectButton(e, cls = '') {
    return flipIcon(btn('Connect', () => connect(e), { cls: 'primary ' + cls, icon: 'arrow', title: `Connect to ${e.name}` }));
  }
  function favButton(e, onChange) {
    const label = on => (on ? 'Remove from favourites' : 'Add to favourites');
    let on = favs().has(e.id);
    const b = h('button', { type: 'button', class: 'btn small icon ghost fav' + (on ? ' on' : ''), title: label(on), 'aria-label': label(on), 'aria-pressed': on ? 'true' : 'false' }, icon('star'));
    b.addEventListener('click', ev => {
      ev.preventDefault();
      ev.stopPropagation();
      on = toggleFav(e.id);
      b.classList.toggle('on', on);
      b.title = tr(label(on));
      b.setAttribute('aria-label', tr(label(on)));
      b.setAttribute('aria-pressed', on ? 'true' : 'false');
      if (onChange) onChange();
    });
    return b;
  }
  function osIcon(e) { return e.osFamily === 'linux' ? 'linux' : e.osFamily === 'windows' ? 'windows' : e.kind === 'WebService' ? 'globe' : 'server'; }
  function stateText(e) { return e.online ? (e.connected ? 'Connected' : 'Online') : 'Offline'; }

  /** Session tile: last screen thumbnail (or an OS-tinted placeholder), online dot, favourite star. */
  function deviceTile(e, extra, onFavChange) {
    const th = e.caps.screen ? thumbOf(e.id) : null;
    const tone = e.osFamily === 'windows' ? 'win' : e.osFamily === 'linux' ? 'lin' : 'oth';
    return h('div', { class: 'device-tile lift' + (e.online ? '' : ' off') },
      h('a', { class: 'thumb ' + tone, href: connectTarget(e), 'aria-label': `Connect to ${e.name}`, onclick: () => addRecent(e.id) },
        th ? h('img', { src: th, alt: '' }) : h('span', { class: 'ph' }, icon(osIcon(e))),
        h('span', { class: 'state' }, statusDot(e), h('span', { text: stateText(e) }))),
      favButton(e, onFavChange),
      h('div', { class: 'info' },
        h('div', { class: 'name ellipsis', text: e.name, title: e.name, dir: 'auto' }),
        h('div', { class: 'mono faint ellipsis', text: e.address }),
        extra ? h('div', { class: 'faint ellipsis when' }, extra) : null));
  }

  // ---------------- Home (connect-first) ----------------
  async function viewHome() {
    const content = layout('Home', 'Connect to a computer in your home');
    const input = h('input', {
      class: 'input connect-input', placeholder: 'Enter computer name or address', 'aria-label': 'Computer name or address',
      autocomplete: 'off', spellcheck: 'false', enterkeyhint: 'go', autocapitalize: 'off', role: 'combobox', 'aria-expanded': 'false',
    });
    const suggest = h('div', { class: 'suggest hidden', role: 'listbox' });
    const go = flipIcon(btn('Connect', () => connectTo(input.value), { cls: 'primary connect-go', icon: 'arrow' }));
    const status = h('div', { class: 'status-line' });
    const alertsSlot = h('div', { class: 'stack' });
    const favGrid = h('div', { class: 'device-grid' });
    const recGrid = h('div', { class: 'device-grid' });
    content.append(
      h('section', { class: 'panel hero' },
        h('div', { class: 'hero-head' }, h('span', { class: 'tile' }, icon('link')),
          h('div', null, h('h2', { text: 'Connect to a computer' }), h('div', { class: 'muted', text: 'Type the name or address of a saved computer, or pick one below.' }))),
        h('div', { class: 'connect-row' }, h('div', { class: 'connect-field' }, icon('search'), input, suggest), go),
        status),
      alertsSlot,
      h('div', { class: 'section-head' }, icon('star'), h('h2', { class: 'section-title grow', text: 'Favourites' })),
      favGrid,
      h('div', { class: 'section-head' }, icon('clock'), h('h2', { class: 'section-title grow', text: 'Recent sessions' }),
        h('a', { class: 'btn small ghost', href: '#/devices' }, h('span', { text: 'All devices' }))),
      recGrid);

    const norm = v => String(v || '').trim().toLowerCase();
    const matches = q => {
      q = norm(q);
      if (!q) return [];
      return state.endpoints.filter(e => [e.name, e.address, e.host].some(v => norm(v).includes(q)))
        .sort((a, b) => Number(b.online) - Number(a.online) || a.name.localeCompare(b.name));
    };
    const closeSuggest = () => { suggest.classList.add('hidden'); input.setAttribute('aria-expanded', 'false'); };
    const showSuggest = list => {
      clear(suggest).append(...list.slice(0, 6).map(e => h('button', {
        type: 'button', class: 'suggest-item', role: 'option', onclick: () => { closeSuggest(); connect(e); },
      }, statusDot(e), h('span', { class: 'grow ellipsis', text: e.name, dir: 'auto' }), h('span', { class: 'mono faint ellipsis', text: e.address }))));
      suggest.classList.toggle('hidden', list.length === 0);
      input.setAttribute('aria-expanded', list.length ? 'true' : 'false');
    };
    const connectTo = q => {
      if (!norm(q)) { input.focus(); return; }
      const list = matches(q);
      const exact = list.find(e => [e.name, e.address, e.host].some(v => norm(v) === norm(q)));
      const target = exact || (list.length === 1 ? list[0] : null);
      if (target) { closeSuggest(); connect(target); return; }
      if (list.length) { showSuggest(list); return; }
      toast(`No saved computer matches "${q.trim()}". Add it in Home RMS Controller first.`, 'err');
    };
    input.addEventListener('input', () => showSuggest(matches(input.value)));
    input.addEventListener('keydown', ev => {
      if (ev.key === 'Enter') { ev.preventDefault(); connectTo(input.value); }
      else if (ev.key === 'ArrowDown') { const f = suggest.querySelector('button'); if (f) { ev.preventDefault(); f.focus(); } }
      else if (ev.key === 'Escape') closeSuggest();
    });
    suggest.addEventListener('keydown', ev => {
      const items = [...suggest.querySelectorAll('button')];
      const i = items.indexOf(document.activeElement);
      if (ev.key === 'ArrowDown' && i < items.length - 1) { ev.preventDefault(); items[i + 1].focus(); }
      if (ev.key === 'ArrowUp') { ev.preventDefault(); (i > 0 ? items[i - 1] : input).focus(); }
      if (ev.key === 'Escape') { closeSuggest(); input.focus(); }
    });
    document.addEventListener('click', function onDoc(ev) {
      if (!document.body.contains(input)) { document.removeEventListener('click', onDoc); return; }
      if (!ev.target.closest('.connect-field')) closeSuggest();
    });

    const draw = () => {
      const byId = new Map(state.endpoints.map(e => [e.id, e]));
      const online = state.endpoints.filter(e => e.online).length;
      clear(status).append(h('span', { class: 'dot' + (online ? ' on' : '') }),
        h('span', { text: `${online} of ${state.endpoints.length} computers online` }), h('span', { class: 'faint', text: '·' }), h('span', { class: 'faint', text: hubLabel() }));
      const f = favs();
      const favList = state.endpoints.filter(e => f.has(e.id));
      clear(favGrid).append(...(favList.length ? favList.map(e => deviceTile(e, null, draw))
        : [h('div', { class: 'empty-tile' }, icon('star'), h('span', { text: 'Star a computer to pin it here.' }))]));
      const rec = store.get('recents', []).map(r => ({ e: byId.get(r.id), t: r.t })).filter(x => x.e).slice(0, 8);
      clear(recGrid).append(...(rec.length ? rec.map(({ e, t }) => deviceTile(e, ['Last session', ' ', fmtAgo(new Date(t).toISOString())], draw))
        : [h('div', { class: 'empty-tile' }, icon('clock'), h('span', { text: 'Computers you connect to appear here.' }))]));
      const unread = state.overview ? state.overview.alerts.unread : 0;
      clear(alertsSlot).append(...(unread ? [h('a', { class: 'alert-banner', href: '#/overview' },
        h('span', { class: 'tile err' }, icon('bell')),
        h('span', { class: 'grow', text: `${unread} unread alert(s)` }),
        h('span', { class: 'btn small' }, h('span', { text: 'Open Fleet' })))] : []));
    };
    const refresh = async () => {
      try {
        await loadEndpoints();
        try { state.overview = await api('/api/v2/overview'); refreshHubLabel(); } catch { /* optional */ }
        draw();
      } catch (err) { clear(recGrid).appendChild(errorBox(err)); }
    };
    if (state.endpoints.length) draw();
    await refresh();
    if (!('ontouchstart' in window)) input.focus();
    every(10000, refresh);
  }

  // ---------------- Settings ----------------
  function segmented(options, current, onPick, label) {
    const wrap = h('div', { class: 'segmented', role: 'radiogroup', 'aria-label': label });
    const draw = cur => clear(wrap).append(...options.map(([v, text]) => h('button', {
      type: 'button', role: 'radio', class: v === cur ? 'on' : '', 'aria-checked': v === cur ? 'true' : 'false', text,
      onclick: () => { draw(v); onPick(v); },
    })));
    draw(current);
    return wrap;
  }
  function viewSettings() {
    const content = layout('Settings', 'Preferences for this browser');
    const setRow = (title, hint, control) => h('div', { class: 'set-row' },
      h('div', { class: 'grow' }, h('div', { class: 'set-title', text: title }), hint ? h('div', { class: 'faint', text: hint }) : null), control);
    const interval = h('select', { class: 'input', 'aria-label': 'Refresh every' },
      [['2000', 'every 2 s'], ['3000', 'every 3 s'], ['5000', 'every 5 s'], ['10000', 'every 10 s']].map(([v, t]) => h('option', { value: v, text: t })));
    interval.value = String(store.get('interval', 3000));
    interval.addEventListener('change', () => store.set('interval', Number(interval.value)));
    const auto = h('input', { type: 'checkbox', checked: store.get('autolive', true), 'aria-label': 'Start live view automatically' });
    auto.addEventListener('change', () => store.set('autolive', auto.checked));
    const panel = (title, ic, ...rows) => h('section', { class: 'panel' }, h('div', { class: 'head' }, icon(ic), h('h2', { text: title })), h('div', { class: 'body flush settings' }, rows));
    content.append(h('div', { class: 'settings-grid' },
      panel('Appearance', 'sun',
        setRow('Theme', 'Aurora dark or Aurora Light.', segmented([['dark', 'Dark'], ['light', 'Light']], theme, v => setTheme(v), 'Theme')),
        setRow('Language', null, segmented([['en', 'English'], ['he', 'עברית']], I18N.lang, v => { if (v !== I18N.lang) I18N.setLanguage(v); }, 'Language'))),
      panel('Remote view', 'monitor',
        setRow('Refresh every', 'How often a new screen frame is requested.', interval),
        setRow('Start live view automatically', null, auto),
        setRow('Default view', null, segmented([['fit', 'Fit to window'], ['actual', 'Actual size']], store.get('fit', true) ? 'fit' : 'actual', v => store.set('fit', v === 'fit'), 'Default view'))),
      panel('Hub', 'server',
        setRow('Central Hub', null, h('span', { class: 'mono muted', text: state.overview ? `${state.overview.hub.machine}:${state.overview.hub.port}` : '--' })),
        setRow('Signed in as', null, h('span', { class: 'mono muted ellipsis', text: state.overview ? state.overview.operator : '--' })),
        setRow('Sign out', 'Ends the session in this browser.', btn('Sign out', signOut, { cls: 'danger small', icon: 'signout' }))),
      panel('Tools', 'deploy',
        h('a', { class: 'set-row link-row', href: '#/overview' }, h('span', { class: 'tile info' }, icon('pulse')),
          h('div', { class: 'grow' }, h('div', { class: 'set-title', text: 'Fleet' }), h('div', { class: 'faint', text: 'Fleet status, live load and alerts' })), flipIcon(h('span', null, icon('arrow')))),
        h('a', { class: 'set-row link-row', href: '#/deploy' }, h('span', { class: 'tile violet' }, icon('deploy')),
          h('div', { class: 'grow' }, h('div', { class: 'set-title', text: 'Deploy apps' }), h('div', { class: 'faint', text: 'Install or upgrade winget packages on Windows agents' })), flipIcon(h('span', null, icon('arrow')))),
        setRow('Recent sessions', 'Clears recent sessions, favourites and screen thumbnails stored in this browser.',
          btn('Clear', async () => {
            if (!(await dialog({ title: 'Clear local history?', message: 'Recent sessions, favourites and screen thumbnails are removed from this browser.', confirm: 'Clear', danger: true }))) return;
            for (const r of store.get('recents', [])) store.del('thumb.' + r.id);
            for (const id of favs()) store.del('thumb.' + id);
            store.del('recents'); store.del('favourites');
            toast('Local history cleared.', 'ok');
          }, { cls: 'small' })))));
    if (!state.overview) api('/api/v2/overview').then(o => { state.overview = o; if (parseRoute().view === 'settings') viewSettings(); }).catch(() => { /* hub panel keeps -- */ });
  }

  // ---------------- Remote view (full window, floating toolbar) ----------------
  async function viewSession(id) {
    const back = () => { location.hash = '#/home'; };
    const root = h('div', { class: 'session' });
    clear(app).appendChild(root);
    let e;
    try { e = (await api(ep(id))).endpoint; }
    catch (err) {
      root.append(h('div', { class: 'session-wait' }, h('strong', { text: err.message }), btn('Back', back, { cls: 'small' })));
      return;
    }
    if (!e.caps.screen) { location.replace(connectTarget(e)); return; }
    addRecent(e.id);
    document.title = `${e.name} · Home RMS`;
    state.cleanups.push(() => { document.title = 'Home RMS Console'; });

    let live = store.get('autolive', true);
    let interval = Number(store.get('interval', 3000)) || 3000;
    let fit = store.get('fit', true);
    let zoom = 1;
    let timer = null, busy = false, lastUrl = null, alive = true, lastThumb = 0, frames = 0;

    const img = h('img', { class: 'remote hidden', alt: `Screen of ${e.name}`, draggable: 'false' });
    const waitText = h('strong', { text: 'Connecting…' });
    const waitHint = h('span', { class: 'muted', text: 'The person at the computer may need to allow screen sharing first.' });
    const spinner = h('span', { class: 'spinner', 'aria-hidden': 'true' });
    const retry = btn('Try again', () => { wait.classList.remove('err'); spinner.classList.remove('hidden'); retry.classList.add('hidden'); waitText.textContent = tr('Connecting…'); setLive(true); }, { cls: 'small hidden', icon: 'refresh' });
    const wait = h('div', { class: 'session-wait' }, spinner, waitText, waitHint, retry);
    const stage = h('div', { class: 'stage' + (fit ? ' fit' : '') }, img, wait);
    const liveDot = h('span', { class: 'dot' });
    const statusText = h('span', { text: 'Connecting…' });

    const tb = (ic, title, fn, cls = '') => btn('', fn, { icon: ic, title, cls: 'icon ghost ' + cls });
    const pauseBtn = tb('pause', 'Pause', () => setLive(!live));
    const fitBtn = tb(fit ? 'actual' : 'fit', fit ? 'Actual size' : 'Fit to window', () => setFit(!fit));
    const fsBtn = tb('fullscreen', 'Full screen', () => {
      if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
      else if (root.requestFullscreen) root.requestFullscreen().catch(() => toast('Full screen is not available here.', 'err'));
    });
    const rate = h('select', { class: 'input rate', 'aria-label': 'Refresh every', title: 'Refresh every' },
      [['2000', '2 s'], ['3000', '3 s'], ['5000', '5 s'], ['10000', '10 s']].map(([v, t]) => h('option', { value: v, text: t })));
    rate.value = String(interval);
    rate.addEventListener('change', () => { interval = Number(rate.value); store.set('interval', interval); schedule(); });
    const linkBtn = (ic, title, href) => h('a', { class: 'btn icon ghost', href, title, 'aria-label': title }, icon(ic));
    const disconnect = btn('Disconnect', back, { cls: 'danger small disconnect', icon: 'cancel' });
    const backBtn = flipIcon(tb('back', 'Back', back));
    const bar = h('div', { class: 'session-bar', role: 'toolbar', 'aria-label': 'Remote session' },
      backBtn,
      h('div', { class: 'who' }, liveDot, h('span', { class: 'ellipsis', text: e.name, dir: 'auto' })),
      h('span', { class: 'sep' }),
      pauseBtn, tb('refresh', 'Refresh now', () => snap()), rate, fitBtn, fsBtn,
      h('span', { class: 'sep' }),
      e.caps.files ? linkBtn('folder', 'Files', `#/e/${encodeURIComponent(e.id)}/files`) : null,
      e.caps.shell ? linkBtn('terminal', 'Shell', `#/e/${encodeURIComponent(e.id)}/shell`) : null,
      linkBtn('pulse', 'Details', `#/e/${encodeURIComponent(e.id)}/telemetry`),
      h('span', { class: 'badge view-only', title: 'The web console shows the screen only. Keyboard, mouse and clipboard control stay in Home RMS Controller.' }, icon('eye'), h('span', { text: 'View only' })),
      disconnect);
    const statusBar = h('div', { class: 'session-status' }, liveDot.cloneNode(), statusText);
    root.append(stage, bar, statusBar);

    // ---- frames ----
    const schedule = () => {
      clearTimeout(timer);
      if (alive && live) timer = setTimeout(() => { if (document.hidden) schedule(); else snap(); }, frames ? interval : 0);
    };
    const setLive = on => {
      live = on;
      pauseBtn.replaceChildren(icon(on ? 'pause' : 'play'));
      pauseBtn.title = tr(on ? 'Pause' : 'Resume');
      pauseBtn.setAttribute('aria-label', pauseBtn.title);
      liveDot.className = 'dot' + (on ? ' on' : '');
      statusBar.firstChild.className = liveDot.className;
      if (on) schedule(); else { clearTimeout(timer); statusText.textContent = tr('Paused'); }
    };
    const saveThumb = () => {
      if (Date.now() - lastThumb < 20000 || !img.naturalWidth) return;
      lastThumb = Date.now();
      try {
        const c = document.createElement('canvas');
        c.width = 360;
        c.height = Math.max(1, Math.round(360 * img.naturalHeight / img.naturalWidth));
        c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
        store.set('thumb.' + e.id, c.toDataURL('image/jpeg', 0.72));
      } catch { /* thumbnail is optional */ }
    };
    img.addEventListener('load', () => { applyZoom(); saveThumb(); });
    const snap = async () => {
      if (busy || !alive) return;
      busy = true;
      try {
        const r = await fetch(`${ep(e.id)}/screen.jpg?t=${Date.now()}`, { cache: 'no-store' });
        if (r.status === 401) { alive = false; return onSignedOut(); }
        if (!r.ok) { const d = await r.json().catch(() => ({})); throw new Error(d.error || `HTTP ${r.status}`); }
        const blob = await r.blob();
        if (!alive) return;
        const url = URL.createObjectURL(blob);
        img.src = url;
        img.classList.remove('hidden');
        wait.classList.add('hidden');
        if (lastUrl) URL.revokeObjectURL(lastUrl);
        lastUrl = url;
        frames++;
        statusText.replaceChildren(h('span', { text: live ? 'Live' : 'Paused' }), ' · ', h('span', { dir: 'ltr', text: `${new Date().toLocaleTimeString()} · ${fmtBytes(blob.size)}` }));
        if (frames === 1) hideSoon();
      } catch (err) {
        statusText.textContent = tr(err.message);
        if (!frames) {
          wait.classList.add('err');
          spinner.classList.add('hidden');
          waitText.textContent = tr(err.message);
          retry.classList.remove('hidden');
        }
        live = false;
        setLive(false);
        statusText.textContent = tr(err.message);
      } finally { busy = false; if (live) schedule(); }
    };

    // ---- fit / zoom (pinch, ctrl+wheel, double-click) ----
    const applyZoom = () => {
      if (fit) { img.style.width = ''; return; }
      img.style.width = Math.round(img.naturalWidth * zoom) + 'px';
    };
    const setFit = (on, z = 1) => {
      fit = on;
      zoom = Math.min(4, Math.max(0.25, z));
      stage.classList.toggle('fit', on);
      fitBtn.replaceChildren(icon(on ? 'actual' : 'fit'));
      fitBtn.title = tr(on ? 'Actual size' : 'Fit to window');
      fitBtn.setAttribute('aria-label', fitBtn.title);
      applyZoom();
    };
    const shownScale = () => (img.naturalWidth ? img.getBoundingClientRect().width / img.naturalWidth : 1);
    img.addEventListener('dblclick', () => setFit(!fit));
    stage.addEventListener('wheel', ev => {
      if (!ev.ctrlKey || !img.naturalWidth) return;
      ev.preventDefault();
      setFit(false, shownScale() * (ev.deltaY < 0 ? 1.15 : 1 / 1.15));
    }, { passive: false });
    const pts = new Map();
    let pinch = null;
    stage.addEventListener('pointerdown', ev => { pts.set(ev.pointerId, ev); if (pts.size === 2) { const [a, b] = [...pts.values()]; pinch = { d: Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY), s: shownScale() }; } });
    stage.addEventListener('pointermove', ev => {
      if (!pts.has(ev.pointerId)) return;
      pts.set(ev.pointerId, ev);
      if (pinch && pts.size === 2 && img.naturalWidth) {
        const [a, b] = [...pts.values()];
        const d = Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY);
        if (pinch.d > 0) setFit(false, pinch.s * d / pinch.d);
      }
    });
    const up = ev => { pts.delete(ev.pointerId); if (pts.size < 2) pinch = null; };
    stage.addEventListener('pointerup', up);
    stage.addEventListener('pointercancel', up);

    // ---- auto-hiding toolbar ----
    let hideTimer = null;
    const hideSoon = () => {
      clearTimeout(hideTimer);
      hideTimer = setTimeout(() => {
        if (!frames || bar.matches(':hover') || bar.contains(document.activeElement)) return hideSoon();
        root.classList.add('chrome-away');
      }, 3200);
    };
    const wake = () => { root.classList.remove('chrome-away'); hideSoon(); };
    root.addEventListener('pointermove', wake);
    root.addEventListener('keydown', wake);
    stage.addEventListener('click', () => { if (root.classList.contains('chrome-away')) wake(); else if (frames) { clearTimeout(hideTimer); root.classList.add('chrome-away'); } });
    bar.addEventListener('focusin', wake);

    const onFs = () => { fsBtn.replaceChildren(icon(document.fullscreenElement ? 'fit' : 'fullscreen')); };
    document.addEventListener('fullscreenchange', onFs);
    state.cleanups.push(() => {
      alive = false;
      clearTimeout(timer);
      clearTimeout(hideTimer);
      document.removeEventListener('fullscreenchange', onFs);
      if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
      if (lastUrl) URL.revokeObjectURL(lastUrl);
    });
    setLive(live);
    if (!live) { snap(); }
    wake();
  }

  // ---------------- Deploy ----------------
  async function viewDeploy() {
    const content = layout('Deploy apps', 'Install or upgrade winget packages on Windows agents');
    const d = state.deploy;
    const q = h('input', { class: 'input grow', placeholder: 'Search the winget catalog (e.g. firefox, 7zip, vlc)…', 'aria-label': 'Search apps' });
    const results = h('div', { class: 'result-list' });
    const resultInfo = h('span', { class: 'muted' });
    const selected = h('div', { class: 'chips' });
    const targets = h('div', { class: 'stack' });
    const jobBox = h('div', { class: 'stack' });
    const deployBtn = btn('Deploy', () => start(), { cls: 'primary', icon: 'deploy' });

    const drawSelected = () => {
      clear(selected).append(...(d.selected.size ? [...d.selected.values()].map(p =>
        h('button', { type: 'button', class: 'chip on', title: 'Remove', text: `${p.name}  ×`, onclick: () => { d.selected.delete(p.id); drawSelected(); drawResults(lastResults); } }))
        : [h('span', { class: 'faint', text: 'No apps selected yet.' })]));
      deployBtn.disabled = !d.selected.size || !d.targets.size;
      deployBtn.querySelector('span').textContent = tr(d.selected.size && d.targets.size ? `Deploy ${d.selected.size} app(s) to ${d.targets.size} endpoint(s)` : 'Deploy');
    };
    let lastResults = [];
    const drawResults = items => {
      lastResults = items;
      clear(results).append(...items.map(p => h('div', { class: 'item' },
        h('div', { class: 'grow' }, h('div', null, h('strong', { text: p.name }), h('span', { class: 'faint', text: p.version ? `  ${p.version}` : '' })),
          h('div', { class: 'mono faint ellipsis', text: p.id + (p.publisher ? ` · ${p.publisher}` : '') })),
        d.selected.has(p.id)
          ? btn('Added', () => { d.selected.delete(p.id); drawSelected(); drawResults(lastResults); }, { cls: 'small' })
          : btn('Add', () => { d.selected.set(p.id, p); drawSelected(); drawResults(lastResults); }, { cls: 'small primary' }))));
    };
    let searchTimer = null;
    const search = async () => {
      try {
        const r = await api(`/api/v2/winget/search?q=${encodeURIComponent(q.value.trim())}&limit=30`);
        if (!r.available) { resultInfo.textContent = tr(r.message); drawResults([]); return; }
        resultInfo.textContent = tr(`${r.total} match(es)${r.total > r.items.length ? `, showing ${r.items.length}` : ''}`);
        drawResults(r.items);
      } catch (err) { resultInfo.textContent = tr(err.message); }
    };
    q.addEventListener('input', () => { clearTimeout(searchTimer); searchTimer = setTimeout(search, 250); });

    const opt = (key, label) => {
      const c = h('input', { type: 'checkbox', checked: d.opts[key] });
      c.addEventListener('change', () => { d.opts[key] = c.checked; });
      return h('label', { class: 'check' }, c, label);
    };

    const drawTargets = list => {
      const rows = list.filter(e => e.isAgent || e.osFamily === 'windows').map(e => {
        const supported = e.caps.deploy;
        const c = h('input', { type: 'checkbox', checked: supported && d.targets.has(e.id), disabled: !supported });
        c.addEventListener('change', () => { if (c.checked) d.targets.add(e.id); else d.targets.delete(e.id); drawSelected(); });
        return h('label', { class: 'check', title: supported ? e.address : 'winget deployment is available on Windows agents only' }, c, statusDot(e),
          h('span', { text: e.name }), h('span', { class: supported ? 'faint' : 'badge warn', text: supported ? e.address : (e.osFamily === 'linux' ? 'Windows only' : 'Agent required') }));
      });
      clear(targets).append(...(rows.length ? rows : [h('div', { class: 'faint', text: 'No Windows agent endpoints saved.' })]));
    };

    const drawJob = j => {
      clear(jobBox).append(h('div', { class: 'panel' },
        h('div', { class: 'head' }, h('h2', { class: 'grow', text: `Deployment ${j.id}` }), h('span', { class: 'badge ' + (j.done ? 'ok' : 'accent'), text: j.done ? 'Finished' : 'Running' }),
          j.done ? null : btn('Cancel', async () => { try { await api(`/api/v2/deploy/${encodeURIComponent(j.id)}/cancel`, { method: 'POST', body: {} }); } catch (err) { toast(err.message, 'err'); } }, { cls: 'small danger' })),
        h('div', { class: 'body stack' }, j.targets.map(t => h('div', { class: 'stack' },
          h('div', { class: 'row' }, h('strong', { text: t.name }), stateBadge(t.status), t.error ? h('span', { class: 'error-box', text: t.error }) : null),
          h('table', { class: 'data' }, h('tbody', null, t.packages.map(p => h('tr', null,
            h('td', { class: 'mono', text: p.id }), h('td', null, stateBadge(p.phase)),
            h('td', null, h('div', { class: 'progress' + (p.phase === 'Succeeded' ? ' ok' : p.phase === 'Failed' ? ' err' : '') }, h('i', { style: { width: Math.max(0, p.percent) + '%' } }))),
            h('td', { class: 'muted', text: p.detail }))))),
          t.log.length ? h('pre', { class: 'out', text: t.log.join('\n') }) : null)))));
    };
    const poll = async () => {
      if (!d.jobId) return;
      try { const j = await api(`/api/v2/deploy/${encodeURIComponent(d.jobId)}`); drawJob(j); if (j.done) { toast(`Deployment ${j.id} finished.`, 'ok'); d.jobId = null; } }
      catch (err) { if (err.status === 404) d.jobId = null; }
    };
    const start = async () => {
      const names = [...d.selected.values()].map(p => p.name).join(', ');
      if (!(await dialog({ title: 'Deploy apps?', message: `${names}\n\nto ${d.targets.size} endpoint(s).`, confirm: 'Deploy' }))) return;
      try {
        const j = await api('/api/v2/deploy', { method: 'POST', body: { packages: [...d.selected.keys()], endpoints: [...d.targets], ...d.opts } });
        d.jobId = j.id;
        drawJob(j);
        toast('Deployment started.', 'ok');
      } catch (err) { toast(err.message, 'err'); }
    };

    content.append(
      h('div', { class: 'cols' },
        h('div', { class: 'panel' },
          h('div', { class: 'head' }, icon('search'), q),
          h('div', { class: 'body flush' }, results),
          h('div', { class: 'body' }, resultInfo)),
        h('div', { class: 'stack' },
          h('div', { class: 'panel' }, h('div', { class: 'head' }, h('h2', { text: 'Selected apps' })), h('div', { class: 'body' }, selected)),
          h('div', { class: 'panel' }, h('div', { class: 'head' }, h('h2', { text: 'Target endpoints' })), h('div', { class: 'body' }, targets)),
          h('div', { class: 'panel' }, h('div', { class: 'head' }, h('h2', { text: 'Options' })),
            h('div', { class: 'body stack' }, opt('silent', 'Silent install'), opt('machineScope', 'Machine scope (all users)'), opt('upgrade', 'Upgrade when already installed'), deployBtn)))),
      jobBox);
    drawSelected();
    search();
    try { drawTargets(await loadEndpoints()); } catch (err) { clear(targets).appendChild(errorBox(err)); }
    if (!d.jobId) {
      try { const r = await api('/api/v2/deploy'); if (r.jobs.length) drawJob(r.jobs[0]); } catch { /* none */ }
    } else poll();
    every(1500, poll);
  }

  boot();
})();
