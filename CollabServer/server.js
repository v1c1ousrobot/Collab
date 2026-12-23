const http = require('http');
const { WebSocketServer, WebSocket } = require('ws');
const { randomUUID } = require('crypto');

const rooms = new Map();
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/plain' }); res.end('Collab relay is running.'); });
const wss = new WebSocketServer({ noServer: true, maxPayload: 8 * 1024 * 1024 });
const send = (ws, msg) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(msg)); };
const broadcast = (room, msg, except) => { for (const peer of room.peers.values()) if (peer !== except) send(peer.ws, msg); };
const users = room => [...room.peers.values()].map(p => ({ ...p.info, id: p.id, host: p.host }));

server.on('upgrade', (req, socket, head) => {
  const url = new URL(req.url, 'http://localhost');
  if (url.pathname !== '/ws' || !url.searchParams.get('room')) { socket.destroy(); return; }
  req.roomCode = url.searchParams.get('room').toLowerCase();
  wss.handleUpgrade(req, socket, head, ws => wss.emit('connection', ws, req));
});

wss.on('connection', (ws, req) => {
  let room, peer, finished = false;
  const finish = () => {
    if (finished) return; finished = true;
    if (room && peer && room.peers.delete(peer.id)) {
      if (peer.host) {
        for (const other of room.peers.values()) other.ws.close(1012, 'Host disconnected');
        rooms.delete(room.code);
      }
      broadcast(room, { t: 'peer_leave', a: peer.id });
      if (!room.peers.size) rooms.delete(room.code);
    }
  };
  ws.on('message', raw => {
    let m; try { m = JSON.parse(raw.toString()); } catch { return; }
    if (m.t === 'ping') { send(ws, { t: 'pong' }); return; }
    if (m.t === 'hello' && !peer) {
      const code = req.roomCode; let r = rooms.get(code);
      const info = (() => { try { return JSON.parse(m.d || '{}'); } catch { return {}; } })();
      if (!r) {
        if (!info.host) { send(ws, { t: 'error', d: 'That room does not exist. Ask the host to start it first.' }); ws.close(); return; }
        if (!m.d || !m.a || m.a !== code) { send(ws, { t: 'error', d: 'Invalid room request.' }); ws.close(); return; }
        r = { code, password: m.b || '', hostId: null, peers: new Map(), pending: new Map(), blocked: new Set() }; rooms.set(code, r);
      }
      if ((m.b || '') !== r.password) { send(ws, { t: 'error', d: 'Room password is incorrect.' }); ws.close(); return; }
      peer = { id: randomUUID().replaceAll('-', ''), ws, info, host: false, device: m.c || '' }; room = r;
      if (info.host && !r.hostId) {
        peer.host = true; r.hostId = peer.id; r.peers.set(peer.id, peer);
        send(ws, { t: 'welcome', a: peer.id, b: 'host', d: JSON.stringify({ users: users(r), blocked: [] }) });
      } else {
        r.pending.set(peer.id, peer); send(ws, { t: 'pending' });
        const host = r.peers.get(r.hostId); if (host) send(host.ws, { t: 'request', a: peer.id, b: info.name || 'Guest', c: peer.device });
      }
      return;
    }
    if (!room || !peer) return;
    if (m.t === 'decide' && peer.host) {
      const joining = room.pending.get(m.a); if (!joining) return;
      room.pending.delete(m.a);
      if (m.b === 'accept') {
        room.peers.set(joining.id, joining);
        send(joining.ws, { t: 'welcome', a: joining.id, b: 'guest', d: JSON.stringify({ users: users(room), blocked: [] }) });
        broadcast(room, { t: 'peer_join', a: joining.id, d: JSON.stringify({ ...joining.info, id: joining.id, host: false }) }, joining);
      } else send(joining.ws, { t: m.b === 'block' ? 'blocked' : 'denied' });
      return;
    }
    if (m.t === 'relay' && room.peers.has(peer.id)) {
      const out = { ...m, f: peer.id };
      if (m.to) { const target = room.peers.get(m.to); if (target) send(target.ws, out); }
      else broadcast(room, out, peer);
    }
  });
  ws.on('close', () => { if (room && peer) room.pending.delete(peer.id); finish(); });
  ws.on('error', () => { if (room && peer) room.pending.delete(peer.id); finish(); });
});

const port = Number(process.env.PORT || 8787);
server.listen(port, '0.0.0.0', () => console.log(`Collab relay listening on ${port}`));
