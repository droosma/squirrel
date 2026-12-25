// WebSocket /api/live (contract: Live updates). Pushes progress of running items, new captures, ask status, research status and research chat answers; the poll watch stays the fallback.
// Closed while the page is hidden. Reconnects after 1, 2, 5, 15 s, then every 15 s.
export const RECONNECT_MS = [1000, 2000, 5000, 15000];

export function connectLive({ onProgress, onSettled, onCreated, onAsk, onResearch, onResearchMessage, onState }, { WebSocketImpl = WebSocket, doc = document, loc = location } = {}) {
  let socket = null;
  let timer = null;
  let attempt = 0;
  let closed = false;
  const state = (open) => onState?.(open);

  function open() {
    if (closed || socket || doc.hidden) return;
    const ws = new WebSocketImpl(`${loc.protocol === 'https:' ? 'wss' : 'ws'}://${loc.host}/api/live`);
    socket = ws;
    ws.onopen = () => { attempt = 0; state(true); };
    ws.onmessage = (event) => {
      let msg;
      try { msg = JSON.parse(event.data); } catch { return; }
      if (msg?.type === 'progress') onProgress?.(msg);
      else if (msg?.type === 'settled') onSettled?.(msg);
      else if (msg?.type === 'created') onCreated?.(msg);
      else if (msg?.type === 'ask') onAsk?.(msg);
      else if (msg?.type === 'research') onResearch?.(msg);
      else if (msg?.type === 'research-message') onResearchMessage?.(msg);
    };
    ws.onclose = () => {
      if (socket !== ws) return; // closed on purpose
      socket = null;
      state(false);
      if (closed || doc.hidden) return;
      timer = setTimeout(open, RECONNECT_MS[Math.min(attempt++, RECONNECT_MS.length - 1)]);
    };
  }

  function drop() {
    clearTimeout(timer);
    timer = null;
    const ws = socket;
    socket = null;
    if (ws) { ws.close(); state(false); }
  }

  const onVisibility = () => { if (doc.hidden) drop(); else { attempt = 0; open(); } };
  doc.addEventListener('visibilitychange', onVisibility);
  open();
  return { close() { closed = true; doc.removeEventListener('visibilitychange', onVisibility); drop(); } };
}
