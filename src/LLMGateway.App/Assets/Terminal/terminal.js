(() => {
  'use strict';

  const bridge = window.chrome && window.chrome.webview;
  const root = document.getElementById('terminal');
  const maxInputChunk = 4096;
  const defaultFontSize = 14;
  const minFontSize = 10;
  const maxFontSize = 28;
  if (!bridge || !root || !window.Terminal || !window.FitAddon) {
    if (bridge) bridge.postMessage({ type: 'failure', message: 'Terminal assets did not initialize.' });
    return;
  }

  const darkPalette = {
    black: '#1c2730',
    red: '#ff716c',
    green: '#7ad6a2',
    yellow: '#f2c76e',
    blue: '#7ab8ee',
    magenta: '#d29be8',
    cyan: '#70d3d0',
    white: '#e8ebf1',
    brightBlack: '#8d99a6',
    brightRed: '#ff918b',
    brightGreen: '#9ce4b8',
    brightYellow: '#f6d58f',
    brightBlue: '#9ac9f3',
    brightMagenta: '#deb3ef',
    brightCyan: '#91e0de',
    brightWhite: '#ffffff'
  };

  const lightPalette = {
    black: '#1c1e23',
    red: '#c5221f',
    green: '#137333',
    yellow: '#b06000',
    blue: '#1a73e8',
    magenta: '#8430ce',
    cyan: '#007b83',
    white: '#495057',
    brightBlack: '#5f6368',
    brightRed: '#d93025',
    brightGreen: '#1e8e3e',
    brightYellow: '#c57600',
    brightBlue: '#1967d2',
    brightMagenta: '#9334e6',
    brightCyan: '#00838f',
    brightWhite: '#1c1e23'
  };

  const terminal = new window.Terminal({
    allowProposedApi: false,
    allowTransparency: true,
    convertEol: false,
    cursorBlink: true,
    cursorStyle: 'bar',
    cursorWidth: 2,
    fontFamily: 'Cascadia Mono, Consolas, Courier New, monospace',
    fontSize: defaultFontSize,
    lineHeight: 1.32,
    scrollback: 10000,
    theme: {
      background: 'rgba(0, 0, 0, 0)',
      foreground: '#e8ebf1',
      cursor: '#4ac3f6',
      selectionBackground: '#264f78',
      ...darkPalette
    }
  });
  const fitAddon = new window.FitAddon.FitAddon();
  let inputEnabled = true;
  let lastColumns = 0;
  let lastRows = 0;

  terminal.loadAddon(fitAddon);
  terminal.open(root);

  function post(message) {
    bridge.postMessage(message);
  }

  function reportViewport() {
    const columns = terminal.cols;
    const rows = terminal.rows;
    if (columns < 2 || rows < 2 || (columns === lastColumns && rows === lastRows)) return;
    lastColumns = columns;
    lastRows = rows;
    post({ type: 'viewport', columns, rows });
  }

  function fit() {
    if (root.clientWidth < 1 || root.clientHeight < 1) return;
    try {
      fitAddon.fit();
      reportViewport();
    } catch (error) {
      post({ type: 'failure', message: String(error).slice(0, 512) });
    }
  }

  function clampFontSize(size) {
    if (typeof size !== 'number' || !Number.isFinite(size)) return defaultFontSize;
    return Math.min(maxFontSize, Math.max(minFontSize, Math.round(size)));
  }

  function setFontSize(nextSize) {
    const clamped = clampFontSize(nextSize);
    if (terminal.options.fontSize === clamped) return;
    terminal.options.fontSize = clamped;
    fit();
    post({ type: 'fontSizeChanged', fontSize: clamped });
  }

  function applyTheme(message) {
    const palette = message.isLight ? lightPalette : darkPalette;
    const background = typeof message.background === 'string' && message.background.length > 0
      ? message.background
      : 'transparent';
    const foreground = typeof message.foreground === 'string' && message.foreground.length > 0
      ? message.foreground
      : (message.isLight ? '#1c1e23' : '#e8ebf1');
    const cursor = typeof message.cursor === 'string' && message.cursor.length > 0
      ? message.cursor
      : (message.isLight ? '#1a73e8' : '#4ac3f6');
    const selectionBackground = typeof message.selectionBackground === 'string' && message.selectionBackground.length > 0
      ? message.selectionBackground
      : (message.isLight ? 'rgba(38, 79, 120, 0.28)' : 'rgba(38, 79, 120, 0.65)');

    document.documentElement.style.colorScheme = message.isLight ? 'light' : 'dark';
    document.documentElement.style.setProperty(
      '--term-scroll-thumb',
      message.isLight ? 'rgba(0, 0, 0, 0.22)' : 'rgba(255, 255, 255, 0.22)'
    );
    document.documentElement.style.setProperty(
      '--term-scroll-thumb-hover',
      message.isLight ? 'rgba(0, 0, 0, 0.38)' : 'rgba(255, 255, 255, 0.40)'
    );

    const isTransparent = background === 'transparent';
    document.documentElement.style.backgroundColor = isTransparent ? 'transparent' : background;
    document.body.style.background = background;
    document.body.style.backgroundColor = isTransparent ? 'transparent' : background;
    document.body.style.color = foreground;
    const viewport = root.querySelector('.xterm-viewport');
    if (viewport) {
      viewport.style.backgroundColor = isTransparent ? 'transparent' : background;
    }
    terminal.options.theme = {
      background: isTransparent ? 'rgba(0, 0, 0, 0)' : background,
      foreground,
      cursor,
      selectionBackground,
      ...palette
    };
    if (typeof message.fontSize === 'number' && Number.isFinite(message.fontSize)) {
      const clamped = clampFontSize(message.fontSize);
      if (terminal.options.fontSize !== clamped) {
        terminal.options.fontSize = clamped;
        fit();
      }
    }
  }

  function postInput(data) {
    for (let offset = 0; offset < data.length;) {
      let end = Math.min(data.length, offset + maxInputChunk);
      const lastCodeUnit = data.charCodeAt(end - 1);
      if (end < data.length && lastCodeUnit >= 0xD800 && lastCodeUnit <= 0xDBFF) end--;
      if (end <= offset) end = Math.min(data.length, offset + 2);
      post({ type: 'input', data: data.slice(offset, end) });
      offset = end;
    }
  }

  function decodeOsc7Path(data) {
    try {
      const url = new URL(data);
      if (url.protocol !== 'file:') return null;
      let path = decodeURIComponent(url.pathname || '');
      if (/^\/[A-Za-z]:/.test(path)) path = path.slice(1);
      return path.replace(/\//g, '\\');
    } catch {
      return null;
    }
  }

  if (terminal.parser && typeof terminal.parser.registerOscHandler === 'function') {
    terminal.parser.registerOscHandler(9, data => {
      if (typeof data === 'string' && data.startsWith('9;')) {
        const cwd = data.slice(2).trim();
        if (cwd.length > 0 && cwd.length <= 1024) post({ type: 'cwd', path: cwd });
        return true;
      }
      return false;
    });

    terminal.parser.registerOscHandler(7, data => {
      if (typeof data === 'string' && data.length > 0) {
        const cwd = decodeOsc7Path(data);
        if (cwd && cwd.length <= 1024) post({ type: 'cwd', path: cwd });
        return true;
      }
      return false;
    });

    terminal.parser.registerOscHandler(133, data => {
      if (typeof data !== 'string' || data.length === 0) return false;
      const parts = data.split(';');
      const state = parts[0];
      if (state === 'A' || state === 'B' || state === 'C' || state === 'D') {
        let exitCode = null;
        if (state === 'D' && parts.length > 1 && /^-?\d+$/.test(parts[1])) {
          const parsed = Number.parseInt(parts[1], 10);
          if (Number.isSafeInteger(parsed)) exitCode = parsed;
        }
        post({ type: 'commandState', state, exitCode });
        return true;
      }
      return false;
    });
  }

  terminal.attachCustomKeyEventHandler(ev => {
    if (ev.type !== 'keydown') return true;
    const ctrl = ev.ctrlKey;
    const shift = ev.shiftKey;
    const alt = ev.altKey;
    const key = typeof ev.key === 'string' ? ev.key.toLowerCase() : '';
    const code = ev.code || '';

    if (alt) return true;

    if (ctrl && shift && (key === 'z' || code === 'KeyZ')) {
      ev.preventDefault();
      post({ type: 'shortcut', action: 'elementMarker' });
      return false;
    }

    if (ctrl && shift && (key === 'c' || code === 'KeyC')) {
      ev.preventDefault();
      if (terminal.hasSelection()) {
        post({ type: 'copy', text: terminal.getSelection() });
        terminal.clearSelection();
      }
      return false;
    }

    if (ctrl && !shift && (key === 'c' || code === 'KeyC')) {
      if (terminal.hasSelection()) {
        ev.preventDefault();
        post({ type: 'copy', text: terminal.getSelection() });
        terminal.clearSelection();
        return false;
      }
      return true;
    }

    if (ctrl && (key === 'v' || code === 'KeyV')) {
      ev.preventDefault();
      post({ type: 'requestPaste' });
      return false;
    }

    if (ctrl && shift && (key === 'a' || code === 'KeyA')) {
      ev.preventDefault();
      terminal.selectAll();
      return false;
    }

    if (ctrl && (key === '=' || key === '+' || code === 'Equal' || code === 'NumpadAdd')) {
      ev.preventDefault();
      setFontSize((terminal.options.fontSize || defaultFontSize) + 1);
      return false;
    }

    if (ctrl && (key === '-' || code === 'Minus' || code === 'NumpadSubtract')) {
      ev.preventDefault();
      setFontSize((terminal.options.fontSize || defaultFontSize) - 1);
      return false;
    }

    if (ctrl && !shift && (key === '0' || code === 'Digit0' || code === 'Numpad0')) {
      ev.preventDefault();
      setFontSize(defaultFontSize);
      return false;
    }

    return true;
  });

  terminal.onData(data => {
    if (!inputEnabled || data.length === 0) return;
    if (data.indexOf('\r') >= 0) post({ type: 'userCommandSubmitted' });
    postInput(data);
  });

  bridge.addEventListener('message', event => {
    const message = event.data;
    if (!message || typeof message !== 'object') return;

    try {
      switch (message.type) {
        case 'write': {
          const binary = atob(message.bytes);
          const bytes = new Uint8Array(binary.length);
          for (let index = 0; index < binary.length; index++) bytes[index] = binary.charCodeAt(index);
          terminal.write(bytes, () => post({ type: 'writeAck', sequence: message.sequence }));
          break;
        }
        case 'reset':
          terminal.reset();
          fit();
          post({ type: 'resetAck', sequence: message.sequence });
          break;
        case 'inputEnabled':
          inputEnabled = Boolean(message.enabled);
          terminal.options.disableStdin = !inputEnabled;
          break;
        case 'focus':
          terminal.focus();
          break;
        case 'theme':
          applyTheme(message);
          break;
        case 'paste':
          if (inputEnabled && typeof message.text === 'string' && message.text.length > 0) {
            terminal.paste(message.text);
          }
          break;
        case 'clear':
          terminal.clear();
          break;
      }
    } catch (error) {
      post({ type: 'failure', message: String(error).slice(0, 512) });
    }
  });

  new ResizeObserver(fit).observe(root);
  fit();
  post({ type: 'ready', columns: terminal.cols, rows: terminal.rows });
  reportViewport();
})();
