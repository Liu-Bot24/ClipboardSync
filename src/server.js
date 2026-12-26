import http from 'node:http';
import https from 'node:https';
import { URL } from 'node:url';
import { WebSocketServer } from 'ws';

import { EventStore } from './event-store.js';
import { normalizeClipboardEvent, ValidationError } from './event-validation.js';
import { createReceiverFilter } from './receive-policy.js';

const DEVICE_ID_PATTERN = /^[A-Za-z0-9_.-]{1,64}$/;
const DEVICE_NAME_PATTERN = /^[^\n\r\t]{1,80}$/;

function sendJson(response, statusCode, body) {
  const payload = JSON.stringify(body);
  response.writeHead(statusCode, {
    'content-type': 'application/json; charset=utf-8',
    'content-length': Buffer.byteLength(payload)
  });
  response.end(payload);
}

function tokenFromRequest(request, url) {
  const authorization = request.headers.authorization || '';
  if (authorization.startsWith('Bearer ')) {
    return authorization.slice('Bearer '.length);
  }
  return null;
}

function isAuthorized(request, url, expectedToken) {
  if (!expectedToken) {
    return true;
  }
  return tokenFromRequest(request, url) === expectedToken;
}

function parseDeviceId(url) {
  const deviceId = url.searchParams.get('deviceId');
  if (!DEVICE_ID_PATTERN.test(deviceId || '')) {
    return null;
  }
  return deviceId;
}

function parseDeviceName(url, deviceId) {
  const deviceName = url.searchParams.get('deviceName') || deviceId;
  if (!DEVICE_NAME_PATTERN.test(deviceName)) {
    return deviceId;
  }
  return deviceName;
}

function normalizeRemoteIp(address = '') {
  if (address.startsWith('::ffff:')) {
    return address.slice('::ffff:'.length);
  }
  if (address === '::1') {
    return '127.0.0.1';
  }
  return address || 'unknown';
}

function hubConfigPayload(config) {
  return {
    type: 'hub.config',
    receiverPolicyRevision: true,
    historyDisplayLimit: config.historyDisplayLimit,
    maxHistoryEntries: config.maxHistoryEntries
  };
}

const defaultReceiverFilter = createReceiverFilter({});

function shouldReceiveLiveEvent(peerDeviceId, event, isSender, allows) {
  if (isSender) {
    return true;
  }
  if (!Array.isArray(event.targetDeviceIds)) {
    return allows(event, peerDeviceId);
  }
  return event.targetDeviceIds.includes(peerDeviceId) && allows(event, peerDeviceId);
}

function shouldSeeHistoryEvent(deviceId, event, allows) {
  if (event.sourceDeviceId === deviceId) {
    return true;
  }
  if (Array.isArray(event.targetDeviceIds) && !event.targetDeviceIds.includes(deviceId)) {
    return false;
  }
  return allows(event, deviceId);
}

export function maxWebSocketMessageBytes(maxPayloadBytes) {
  return Math.ceil(maxPayloadBytes * 1.5) + 65_536;
}

export function sendSocketJson(ws, body, maxBufferedBytes = 64 * 1024 * 1024) {
  if (ws.readyState !== ws.OPEN) {
    return false;
  }
  try {
    const serialized = typeof body === 'string' ? body : JSON.stringify(body);
    if ((ws.bufferedAmount || 0) + Buffer.byteLength(serialized) > maxBufferedBytes) {
      ws.terminate?.();
      return false;
    }
    ws.send(serialized);
    return true;
  } catch {
    return false;
  }
}

export async function createClipboardHubServer(config) {
  config = {
    maxHistoryEntries: 150,
    historyDisplayLimit: 30,
    maxPayloadBytes: 33_554_432,
    duplicateContentWindowMs: 30_000,
    replacementProofMs: 10_000,
    maxQueuedEntries: 256,
    maxQueuedBytes: 128 * 1024 * 1024,
    heartbeatMs: 30_000,
    maintenanceMs: 60_000,
    maxControlMessageBytes: 128 * 1024,
    maxControlMessagesPerSecond: 8,
    ...config
  };
  const store = new EventStore(config.historyPath, {
    maxHistoryEntries: config.maxHistoryEntries,
    maxHistoryBytes: config.maxHistoryBytes,
    maxHistoryAgeMs: config.maxHistoryAgeMs,
    maxQueuedEntries: config.maxQueuedEntries,
    maxQueuedBytes: config.maxQueuedBytes
  });
  const clients = new Map();
  const clientsByDeviceId = new Map();
  const pendingClients = new Set();
  const receiverFiltersByDeviceId = new Map();
  const wss = new WebSocketServer({ noServer: true, maxPayload: maxWebSocketMessageBytes(config.maxPayloadBytes) });
  let heartbeat = null;
  let maintenance = null;
  let queuedBytes = 0;
  let queuedEntries = 0;

  function desktopDevices() {
    return [...clients.values()].map((client) => ({
      deviceId: client.deviceId,
      deviceName: client.deviceName,
      ip: client.ip,
      connectedAt: client.connectedAt
    }));
  }

  // Approved phones are addressable even while suspended. They do not count as
  // live WebSockets. Omitting an IP avoids inheriting another DHCP user's rules.
  const mobile = config.mobile && await import('../mobile-hub/server.js').then(({ mobileServer }) =>
    mobileServer(config.mobile, {
      store, desktopDevices, maxPayloadBytes: config.maxPayloadBytes,
      changed(id) {
        if (id) {
          const ws = clientsByDeviceId.get(id);
          if (ws) {
            clients.delete(ws);
            clientsByDeviceId.delete(id);
            ws.terminate();
          }
          receiverFiltersByDeviceId.delete(id);
        }
        broadcastDevices();
      },
      visible: (id, event) => shouldSeeHistoryEvent(id, event, receiverFilterForDevice(id)),
      publish: event => publish(event)
    }));

  function currentDevices() {
    return desktopDevices().concat(mobile ? mobile.devices() : []);
  }

  async function publish(event, sender) {
    const stored = await store.append(event);
    if (!stored) return { status: 'duplicate' };
    const serialized = JSON.stringify(stored);
    let forwarded = 0;
    for (const [peer, info] of clients.entries()) {
      if (peer.readyState === peer.OPEN &&
          shouldReceiveLiveEvent(info.deviceId, stored, peer === sender, info.receiverFilter) &&
          sendSocketJson(peer, serialized) && peer !== sender) forwarded++;
    }
    return { status: 'stored', id: stored.id, forwarded };
  }

  function broadcastDevices() {
    const message = JSON.stringify({ type: 'hub.devices', devices: currentDevices() });
    for (const peer of clients.keys()) {
      sendSocketJson(peer, message);
    }
  }

  function broadcastHistoryCleared() {
    for (const peer of clients.keys()) {
      sendSocketJson(peer, { type: 'hub.history-cleared' });
    }
  }

  function receiverFilterForDevice(deviceId) {
    const client = clients.get(clientsByDeviceId.get(deviceId));
    return client?.receiverFilter || receiverFiltersByDeviceId.get(deviceId) || defaultReceiverFilter;
  }

  function authorize(request, url) {
    if (!mobile) return isAuthorized(request, url, config.token);
    try {
      const id = mobile.desktop(request);
      return !url.searchParams.has('deviceId') || parseDeviceId(url) === id;
    } catch { return false; }
  }

  const server = mobile ? https.createServer(mobile.tls) : http.createServer();
  server.on('request', (request, response) => {
    let url;
    try { url = new URL(request.url, 'http://localhost'); } catch {
      sendJson(response, 400, { error: 'invalid request URL' });
      return;
    }

    if (mobile && url.pathname.startsWith('/v1/pair/')) {
      void mobile.pairing(request, response, url.pathname, false);
      return;
    }
    if ((mobile || url.pathname !== '/health') && !authorize(request, url)) {
      sendJson(response, 401, {error:'unauthorized'});
      return;
    }
    response.setHeader('Cache-Control', 'no-store');
    if (request.method === 'GET' && url.pathname === '/health') {
      sendJson(response, 200, {
        status: 'ok',
        service: 'clipboard-hub',
        connections: clients.size,
        historyMaintenance: store.maintenanceError ? 'failed' : 'ok'
      });
      return;
    }

    if (request.method === 'GET' && url.pathname === '/v1/history') {
      const deviceId = parseDeviceId(url);
      if (!deviceId) {
        sendJson(response, 400, { error: 'invalid deviceId' });
        return;
      }
      const limit = url.searchParams.get('limit') || config.historyDisplayLimit;
      const allows = receiverFilterForDevice(deviceId);
      const events = store.recentWhere(limit, (event) => shouldSeeHistoryEvent(deviceId, event, allows));
      // Apply the ID inside the already-authorized, size-limited window.
      const id = url.searchParams.get('eventId');
      sendJson(response, 200, { events: id === null ? events : events.filter(event => event.id === id) });
      return;
    }

    if (request.method === 'GET' && url.pathname === '/v1/config') {
      sendJson(response, 200, hubConfigPayload(config));
      return;
    }

    if (request.method === 'DELETE' && url.pathname === '/v1/history') {
      store.clear()
        .then((cleared) => {
          broadcastHistoryCleared();
          sendJson(response, 200, { cleared });
        })
        .catch(() => sendJson(response, 500, { error: 'internal server error' }));
      return;
    }

    if (request.method === 'GET' && url.pathname === '/v1/devices') {
      sendJson(response, 200, { devices: currentDevices() });
      return;
    }

    sendJson(response, 404, { error: 'not found' });
  });

  server.on('upgrade', (request, socket, head) => {
    socket.on('error', () => socket.destroy());
    let url;
    try { url = new URL(request.url, 'http://localhost'); } catch {
      socket.end('HTTP/1.1 400 Bad Request\r\n\r\n');
      return;
    }
    if (url.pathname !== '/v1/ws') {
      socket.write('HTTP/1.1 404 Not Found\r\n\r\n');
      socket.destroy();
      return;
    }
    if (!authorize(request, url)) {
      socket.write('HTTP/1.1 401 Unauthorized\r\n\r\n');
      socket.destroy();
      return;
    }

    const deviceId = parseDeviceId(url);
    if (!deviceId || (mobile && /^mobile-[0-9a-f-]{36}$/.test(deviceId))) {
      socket.write('HTTP/1.1 400 Bad Request\r\n\r\n');
      socket.destroy();
      return;
    }
    const deviceName = mobile ? mobile.desktopName(deviceId) : parseDeviceName(url, deviceId);
    const ip = normalizeRemoteIp(request.socket.remoteAddress);

    wss.handleUpgrade(request, socket, head, (ws) => {
      wss.emit('connection', ws, request, { deviceId, deviceName, ip });
    });
  });

  wss.on('connection', (ws, _request, clientInfo) => {
    ws.on('error', () => ws.terminate());
    ws.isAlive = true;
    let registered = false;
    let proofTimer = null;

    // A relay can deliver an upgrade its client already abandoned. Replace a
    // live connection for the same device only after the newcomer proves it
    // is alive, so a stale handshake cannot evict the current one.
    function register() {
      if (registered || ws.readyState !== ws.OPEN) return;
      if (mobile && !mobile.paired(clientInfo.deviceId)) { ws.terminate(); return; }
      registered = true;
      clearTimeout(proofTimer);
      pendingClients.delete(ws);
      const existing = clientsByDeviceId.get(clientInfo.deviceId);
      if (existing && existing !== ws) {
        clients.delete(existing);
        existing.close(4000, 'device replaced');
      }
      clients.set(ws, { ...clientInfo, receiverFilter: defaultReceiverFilter, connectedAt: new Date().toISOString() });
      clientsByDeviceId.set(clientInfo.deviceId, ws);
      broadcastDevices();
    }

    ws.on('pong', () => {
      ws.isAlive = true;
      register();
    });
    sendSocketJson(ws, hubConfigPayload(config));
    if (clientsByDeviceId.has(clientInfo.deviceId)) {
      pendingClients.add(ws);
      proofTimer = setTimeout(() => ws.terminate(), config.replacementProofMs);
      proofTimer.unref?.();
      try { ws.ping(); } catch { ws.terminate(); }
    } else {
      register();
    }
    let controlWindowStarted = Date.now();
    let controlMessages = 0;

    function applyReceiverPolicy(input) {
      const senderInfo = clients.get(ws);
      if (!senderInfo) return;
      if (input.policyRevision !== undefined && (!Number.isSafeInteger(input.policyRevision) || input.policyRevision < 1)) {
        sendSocketJson(ws, { type: 'error', message: 'invalid receiver policy revision' });
        return;
      }
      const now = Date.now();
      if (now - controlWindowStarted >= 1000) {
        controlWindowStarted = now;
        controlMessages = 0;
      }
      if (controlMessages++ >= config.maxControlMessagesPerSecond) {
        sendSocketJson(ws, { type: 'error', code: 'control-rate-limited', message: 'receiver policy rate limit; retry later' });
        return;
      }
      const receiverFilter = createReceiverFilter(input.policy);
      clients.set(ws, { ...senderInfo, receiverFilter });
      receiverFiltersByDeviceId.set(senderInfo.deviceId, receiverFilter);
      sendSocketJson(ws, { type: 'hub.receiver-policy-updated', policyRevision: input.policyRevision });
    }

    ws.on('message', async (data) => {
      register();
      const bytes = data.length;
      let input;
      // Reserve a small synchronous control budget independently of disk-backed work.
      if (bytes <= config.maxControlMessageBytes) {
        try {
          input = JSON.parse(data.toString());
          if (input?.type === 'client.receiver-policy') {
            applyReceiverPolicy(input);
            return;
          }
        } catch (error) {
          sendSocketJson(ws, { type: 'error', message: error instanceof SyntaxError ? error.message : 'invalid receiver policy' });
          return;
        }
      }
      if (queuedEntries >= config.maxQueuedEntries || queuedBytes + bytes > config.maxQueuedBytes) {
        sendSocketJson(ws, { type: 'error', message: 'history queue is full; retry later' });
        return;
      }
      queuedEntries += 1;
      queuedBytes += bytes;
      try {
        const senderInfo = clients.get(ws);
        if (!senderInfo) return;
        input ??= JSON.parse(data.toString());
        if (input?.type === 'client.receiver-policy') {
          sendSocketJson(ws, { type: 'error', message: 'receiver policy exceeds the control message byte limit' });
          return;
        }
        const normalized = normalizeClipboardEvent(input, {
          maxPayloadBytes: config.maxPayloadBytes,
          sourceDeviceId: senderInfo.deviceId
        });
        const result = await publish({ ...normalized, sourceIp: senderInfo.ip }, ws);
        if (result.status === 'duplicate') {
          sendSocketJson(ws, { type: 'clipboard.ack', clientEventId: normalized.clientEventId, status: 'duplicate' });
          return;
        }

        if (normalized.clientEventId) sendSocketJson(ws, { type: 'clipboard.ack', clientEventId: normalized.clientEventId, id: result.id, status: 'stored' });
      } catch (error) {
        const message =
          error instanceof SyntaxError || error instanceof ValidationError
            ? error.message
            : 'internal server error';
        sendSocketJson(ws, { type: 'error', message });
      } finally {
        queuedEntries -= 1;
        queuedBytes -= bytes;
      }
    });

    ws.on('close', () => {
      clearTimeout(proofTimer);
      pendingClients.delete(ws);
      if (!registered) return;
      clients.delete(ws);
      if (clientsByDeviceId.get(clientInfo.deviceId) === ws) {
        clientsByDeviceId.delete(clientInfo.deviceId);
      }
      broadcastDevices();
    });
  });

  return {
    async listen() {
      await store.ready();
      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(config.port, config.host, resolve);
      });
      if (mobile) {
        try { await mobile.listen(); }
        catch (error) { server.close(); throw error; }
      }
      heartbeat = setInterval(() => {
        for (const ws of clients.keys()) {
          if (!ws.isAlive) { ws.terminate(); continue; }
          ws.isAlive = false;
          try { ws.ping(); } catch { ws.terminate(); }
        }
      }, config.heartbeatMs);
      heartbeat.unref();
      maintenance = setInterval(() => { store.maintain().catch(() => {}); }, config.maintenanceMs);
      maintenance.unref();
    },
    address() {
      return server.address();
    },
    mobileAddress() { return mobile?.address(); },
    async close() {
      clearInterval(heartbeat);
      clearInterval(maintenance);
      if (mobile) await mobile.close();
      for (const client of [...clients.keys(), ...pendingClients]) {
        client.terminate();
      }
      if (mobile) server.closeAllConnections();
      await new Promise((resolve, reject) => {
        server.close((error) => (error ? reject(error) : resolve()));
      });
      wss.close();
      await store.maintain();
    }
  };
}
