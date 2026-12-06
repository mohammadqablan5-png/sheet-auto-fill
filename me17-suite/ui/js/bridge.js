/* Bridge between the UI and the C# AppController.
   - Desktop app: WebView2 (window.chrome.webview)
   - Development:  `me17 serve` → WebSocket on the same origin
   - Opened as a plain file: PREVIEW mode with sample data (no engine, nothing is sent anywhere) */
window.Bridge = (() => {
  let seq = 0;
  const pending = new Map();
  const handlers = {};
  let kind = 'preview';
  let send = null;
  let ready;

  function dispatch(raw) {
    const m = typeof raw === 'string' ? JSON.parse(raw) : raw;
    if (m.type === 'reply') {
      const p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      m.ok ? p.resolve(m.result) : p.reject(Object.assign(new Error(m.error || 'failed'), { code: m.code }));
    } else if (m.type === 'event') {
      (handlers[m.name] || []).forEach(fn => { try { fn(m.data); } catch (e) { console.error(e); } });
    }
  }

  if (window.chrome && window.chrome.webview) {
    kind = 'webview2';
    window.chrome.webview.addEventListener('message', e => dispatch(e.data));
    send = s => window.chrome.webview.postMessage(s);
    ready = Promise.resolve();
  } else if (location.protocol.startsWith('http')) {
    kind = 'websocket';
    const ws = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws');
    ws.onmessage = e => dispatch(e.data);
    ws.onclose = () => (handlers.hostLost || []).forEach(fn => fn());
    send = s => ws.send(s);
    ready = new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  } else {
    ready = Promise.resolve();
  }

  function call(cmd, args = {}) {
    if (kind === 'preview') return window.PreviewHost ? window.PreviewHost(cmd, args) : Promise.reject(new Error('No host'));
    const id = ++seq;
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      send(JSON.stringify({ id, cmd, args }));
    });
  }

  function on(name, fn) { (handlers[name] = handlers[name] || []).push(fn); }

  return { get kind() { return kind; }, ready, call, on };
})();
