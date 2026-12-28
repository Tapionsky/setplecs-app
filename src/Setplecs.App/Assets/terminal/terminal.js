// Bridge between the terminal and Setplecs (WebView2).
// JSON message protocol (no host objects are exposed to the page):
//   page → host: {t:'ready',cols,rows} {t:'in',d} {t:'resize',cols,rows} {t:'copy',d} {t:'paste'} {t:'font',size} {t:'focus-out'}
//   host → page: {t:'out',d:base64} {t:'paste',d} {t:'state',connected,text} {t:'reset'} {t:'focus'} {t:'font',size} {t:'find'}
'use strict';
(function () {
  const host = window.chrome && window.chrome.webview;
  const post = (m) => { if (host) host.postMessage(m); };

  // The page is written in English; the host passes the language of the application in the URL.
  const spanish = new URLSearchParams(location.search).get('lang') === 'es';
  const tr = (en, es) => (spanish ? es : en);
  if (spanish) {
    document.documentElement.lang = 'es';
    const label = (id, attribute, text) => document.getElementById(id).setAttribute(attribute, text);
    label('term', 'aria-label', 'Terminal SSH');
    label('findText', 'aria-label', 'Buscar en el terminal');
    label('findText', 'placeholder', 'Buscar en el terminal');
    label('findPrev', 'title', 'Anterior (Mayús+Intro)');
    label('findNext', 'title', 'Siguiente (Intro)');
    label('findClose', 'title', 'Cerrar (Esc)');
  }

  let fontSize = 15;
  let connected = false;

  const term = new Terminal({
    allowProposedApi: true,
    cursorBlink: true,
    scrollback: 10000,
    fontFamily: '"Cascadia Mono", "Cascadia Code", Consolas, monospace',
    fontSize,
    lineHeight: 1.15,
    macOptionIsMeta: false,
    rightClickSelectsWord: false,
    screenReaderMode: false,
    theme: {
      background: '#0a1112', foreground: '#ece6dc', cursor: '#86f2bd', cursorAccent: '#0a1112',
      selectionBackground: '#5a3a2e', selectionInactiveBackground: '#3c2c26',
      black: '#1b1d1e', red: '#ff7a6b', green: '#5cc27b', yellow: '#e8c46a', blue: '#7aa7e0', magenta: '#c792ea', cyan: '#6cc5c9', white: '#d8d2c8',
      brightBlack: '#6f6a63', brightRed: '#ff9a8d', brightGreen: '#7fd89a', brightYellow: '#f3d58b', brightBlue: '#9cc1f0', brightMagenta: '#d7aef3', brightCyan: '#8fdadd', brightWhite: '#f3eee6',
    },
  });
  const fit = new FitAddon.FitAddon();
  const search = new SearchAddon.SearchAddon();
  const unicode = new Unicode11Addon.Unicode11Addon();
  term.loadAddon(fit);
  term.loadAddon(search);
  term.loadAddon(unicode);
  term.unicode.activeVersion = '11';
  term.open(document.getElementById('term'));

  // ───────── size ─────────
  let lastCols = 0, lastRows = 0, fitTimer = 0;
  function doFit() {
    try { fit.fit(); } catch (e) { return; }
    if (term.cols !== lastCols || term.rows !== lastRows) {
      lastCols = term.cols; lastRows = term.rows;
      post({ t: 'resize', cols: term.cols, rows: term.rows });
    }
  }
  const ro = new ResizeObserver(() => { clearTimeout(fitTimer); fitTimer = setTimeout(doFit, 40); });
  ro.observe(document.getElementById('wrap'));

  // ───────── input ─────────
  // Input goes to the SSH channel as is: Setplecs never interprets it as local commands.
  term.onData((d) => { if (connected) post({ t: 'in', d }); });
  term.onBinary((d) => { if (connected) post({ t: 'bin', d: btoa(d) }); });

  function copySelection() {
    const s = term.getSelection();
    if (s) { post({ t: 'copy', d: s }); term.clearSelection(); return true; }
    return false;
  }
  function setFont(size) {
    fontSize = Math.max(9, Math.min(32, size));
    term.options.fontSize = fontSize;
    doFit();
    post({ t: 'font', size: fontSize });
  }

  term.attachCustomKeyEventHandler((e) => {
    if (e.type !== 'keydown') return true;
    const ctrl = e.ctrlKey, shift = e.shiftKey, alt = e.altKey;
    // Copy / paste with the usual conventions of Windows terminals.
    if (ctrl && shift && !alt && e.code === 'KeyC') { copySelection(); e.preventDefault(); return false; }
    if ((ctrl && shift && !alt && e.code === 'KeyV') || (shift && !ctrl && !alt && e.key === 'Insert')) { post({ t: 'paste' }); e.preventDefault(); return false; }
    if (ctrl && !shift && !alt && e.key === 'Insert') { copySelection(); e.preventDefault(); return false; }
    // Find in the scrollback.
    if (ctrl && shift && !alt && e.code === 'KeyF') { openFind(); e.preventDefault(); return false; }
    // Font size.
    if (ctrl && !alt && (e.key === '+' || e.key === '=' || e.code === 'NumpadAdd')) { setFont(fontSize + 1); e.preventDefault(); return false; }
    if (ctrl && !alt && (e.key === '-' || e.code === 'NumpadSubtract')) { setFont(fontSize - 1); e.preventDefault(); return false; }
    if (ctrl && !alt && (e.key === '0' || e.code === 'Numpad0')) { setFont(15); e.preventDefault(); return false; }
    // Setplecs shortcuts that leave the terminal: Ctrl+Shift+K goes back to the inventory search, Ctrl+Tab switches tabs.
    if (ctrl && shift && e.code === 'KeyK') { post({ t: 'focus-out', k: 'search' }); e.preventDefault(); return false; }
    if (ctrl && e.key === 'Tab') { post({ t: 'focus-out', k: shift ? 'prev-tab' : 'next-tab' }); e.preventDefault(); return false; }
    return true; // everything else (Ctrl+C, Ctrl+D, Ctrl+F, arrows, F1–F12…) goes to the remote
  });

  // ───────── own context menu ─────────
  const menu = document.getElementById('menu');
  function closeMenu() { menu.style.display = 'none'; }
  document.addEventListener('contextmenu', (e) => {
    e.preventDefault();
    const hasSel = term.hasSelection();
    menu.innerHTML = '';
    const item = (text, key, enabled, fn) => {
      const d = document.createElement('div');
      d.setAttribute('role', 'menuitem');
      d.innerHTML = `<span>${text}</span><small>${key}</small>`;
      if (!enabled) d.className = 'off';
      else d.addEventListener('click', () => { closeMenu(); fn(); term.focus(); });
      menu.appendChild(d);
    };
    const shiftKey = tr('Ctrl+Shift+', 'Ctrl+Mayús+');
    item(tr('Copy', 'Copiar'), shiftKey + 'C', hasSel, copySelection);
    item(tr('Paste', 'Pegar'), shiftKey + 'V', connected, () => post({ t: 'paste' }));
    item(tr('Select all', 'Seleccionar todo'), '', true, () => term.selectAll());
    item(tr('Find…', 'Buscar…'), shiftKey + 'F', true, openFind);
    item(tr('Clear local screen', 'Limpiar pantalla local'), '', true, () => term.clear());
    menu.style.left = Math.min(e.clientX, window.innerWidth - 230) + 'px';
    menu.style.top = Math.min(e.clientY, window.innerHeight - 190) + 'px';
    menu.style.display = 'block';
  });
  document.addEventListener('mousedown', (e) => { if (!menu.contains(e.target)) closeMenu(); });
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape') closeMenu(); }, true);

  // ───────── find ─────────
  const find = document.getElementById('find');
  const findText = document.getElementById('findText');
  const findCount = document.getElementById('findCount');
  const decorations = { matchBackground: '#5a3a2e', activeMatchBackground: '#86f2bd', matchOverviewRuler: '#86f2bd', activeMatchColorOverviewRuler: '#86f2bd' };
  search.onDidChangeResults && search.onDidChangeResults((r) => {
    findCount.textContent = r && r.resultCount > 0 ? `${r.resultIndex + 1} ${tr('of', 'de')} ${r.resultCount}` : (findText.value ? tr('No matches', 'Sin coincidencias') : '');
  });
  function openFind() {
    find.classList.add('open');
    const s = term.getSelection();
    if (s && s.length < 200 && !s.includes('\n')) findText.value = s;
    findText.focus(); findText.select();
    if (findText.value) search.findNext(findText.value, { decorations, incremental: true });
  }
  function closeFind() { find.classList.remove('open'); search.clearDecorations(); findCount.textContent = ''; term.focus(); }
  findText.addEventListener('input', () => search.findNext(findText.value, { decorations, incremental: true }));
  findText.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') { e.preventDefault(); e.shiftKey ? search.findPrevious(findText.value, { decorations }) : search.findNext(findText.value, { decorations }); }
    else if (e.key === 'Escape') { e.preventDefault(); closeFind(); }
  });
  document.getElementById('findNext').onclick = () => search.findNext(findText.value, { decorations });
  document.getElementById('findPrev').onclick = () => search.findPrevious(findText.value, { decorations });
  document.getElementById('findClose').onclick = closeFind;

  // ───────── messages from the host ─────────
  function b64ToBytes(b64) {
    const bin = atob(b64);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }
  if (host) {
    host.addEventListener('message', (ev) => {
      const m = ev.data;
      if (!m || typeof m !== 'object' || typeof m.t !== 'string') return;
      switch (m.t) {
        case 'out': if (typeof m.d === 'string') term.write(b64ToBytes(m.d)); break;
        case 'paste': if (typeof m.d === 'string' && connected) term.paste(m.d); break; // respects the “bracketed paste” mode of the remote
        case 'state':
          connected = !!m.connected;
          term.options.cursorBlink = connected;
          term.options.disableStdin = !connected;
          if (typeof m.text === 'string' && m.text) term.write(`\r\n\x1b[38;2;185;179;170m── ${m.text} ──\x1b[0m\r\n`);
          break;
        case 'reset': term.reset(); break;
        case 'focus': term.focus(); break;
        case 'find': openFind(); break;
        case 'font': if (typeof m.size === 'number') setFont(m.size); break;
      }
    });
  }

  // First fit once the font is ready, then tell the host the real size.
  const ready = () => { doFit(); post({ t: 'ready', cols: term.cols, rows: term.rows, font: fontSize }); term.focus(); };
  if (document.fonts && document.fonts.ready) document.fonts.ready.then(() => setTimeout(ready, 0)); else setTimeout(ready, 50);
})();
