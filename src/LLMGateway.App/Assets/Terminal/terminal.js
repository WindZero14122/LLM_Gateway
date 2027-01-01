(() => {
  'use strict';

  const bridge = window.chrome && window.chrome.webview;
  const root = document.getElementById('terminal');
  const maxInputChunk = 4096;
  if (!bridge || !root || !window.Terminal || !window.FitAddon) {
    if (bridge) bridge.postMessage({ type: 'failure', message: 'Terminal assets did not initialize.' });
    return;
  }

  const terminal = new window.Terminal({
    allowProposedApi: false,
    convertEol: false,
    cursorBlink: true,
    fontFamily: 'Cascadia Mono, Consolas, monospace',
    fontSize: 13,
    scrollback: 10000,
    theme: {
      background: '#101820',
      foreground: '#e8eef3',
      cursor: '#4ac3f6',
      selectionBackground: '#40596d',
      black: '#1c2730',
      red: '#ff716c',
      green: '#7ad6a2',
      yellow: '#f2c76e',
      blue: '#7ab8ee',
      magenta: '#d29be8',
      cyan: '#70d3d0',
      white: '#e8eef3',
      brightBlack: '#73818d',
      brightRed: '#ff918b',
      brightGreen: '#9ce4b8',
      brightYellow: '#f6d58f',
      brightBlue: '#9ac9f3',
      brightMagenta: '#deb3ef',
      brightCyan: '#91e0de',
      brightWhite: '#ffffff'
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

  terminal.onData(data => {
    if (inputEnabled && data.length > 0) postInput(data);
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
