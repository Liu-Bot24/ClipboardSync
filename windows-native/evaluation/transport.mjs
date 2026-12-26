import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { createConnection, createServer } from 'node:net';
import { request } from 'node:http';
import { setTimeout as sleep } from 'node:timers/promises';
import WebSocket from 'ws';

export async function until(description, check, timeoutMs = 15_000, interval = 80) {
  const end = performance.now() + timeoutMs;
  do {
    const result = await check();
    if (result) return result;
    await sleep(interval);
  } while (performance.now() < end);
  throw new Error('Timed out: ' + description);
}

export class Driver {
  constructor(executable, cwd) {
    this.child = spawn(executable, ['--qualification-driver'], { cwd, windowsHide: true,
      stdio: ['pipe', 'pipe', 'inherit'] });
    this.queue = [];
    this.closed = new Promise(resolve => this.child.once('close', resolve));
    const fail = error => {
      this.failure = error;
      for (const pending of this.queue.splice(0)) pending.reject(error);
    };
    this.child.on('error', fail);
    this.child.stdin.on('error', fail);
    this.closed.then(code => fail(new Error('Station driver ended (' + code + ')')));
    createInterface({ input: this.child.stdout }).on('line', line => {
      const pending = this.queue.shift();
      if (!pending) return;
      try {
        const reply = JSON.parse(line);
        if (!reply.ok) throw new Error(reply.error);
        pending.resolve(reply.value);
      } catch (error) { pending.reject(error); }
    });
  }

  async call(command, fields = {}) {
    if (this.failure) throw this.failure;
    let timeout;
    try {
      return await new Promise((resolve, reject) => {
        this.queue.push({ resolve, reject });
        timeout = setTimeout(() => {
          this.failure = new Error('Station driver timed out: ' + command);
          reject(this.failure);
          this.child.kill();
        }, 30_000);
        this.child.stdin.write(JSON.stringify({ command, ...fields }) + '\n');
      });
    } finally { clearTimeout(timeout); }
  }

  async clipboard(action, fields) {
    for (let round = 0; ; round++) {
      try { return await this.call('clipboard', { action, ...fields }); }
      catch (error) {
        if (round === 8 || !/clipboard is busy|OpenClipboard|0x800401D0|owner window is hung/i.test(error.message))
          throw new Error(action + ': ' + error.message);
        await sleep(40 * (round + 1));
      }
    }
  }

  async close() {
    this.child.stdin.end();
    const timeout = setTimeout(() => this.child.kill(), 4_000);
    try { await this.closed; }
    finally { clearTimeout(timeout); }
  }
}

export async function localServer(handler) {
  const listener = createServer(handler);
  await new Promise((resolve, reject) => {
    listener.once('error', reject);
    listener.listen(0, '127.0.0.1', resolve);
  });
  return listener;
}

export function get(base, path) {
  const endpoint = new URL(path, base);
  assert.equal(endpoint.hostname, '127.0.0.1');
  return new Promise((resolve, reject) => {
    const req = request(endpoint, { agent: false, timeout: 4000 }, res => {
      res.on('error', reject);
      let data = '';
      res.setEncoding('utf8').on('data', chunk => { data += chunk; });
      res.on('end', () => {
        try {
          if (res.statusCode !== 200) throw new Error('Hub HTTP ' + res.statusCode + ' ' + endpoint.pathname);
          resolve(JSON.parse(data));
        } catch (error) { reject(error); }
      });
    });
    req.on('error', reject);
    req.on('timeout', () => req.destroy(new Error('Hub HTTP timeout')));
    req.end();
  });
}

export async function openPeer(hub, id) {
  const endpoint = new URL('/v1/ws', hub);
  endpoint.protocol = 'ws:';
  endpoint.searchParams.set('deviceId', id);
  const ws = new WebSocket(endpoint, { agent: false });
  const messages = [];
  let error;
  ws.on('error', caught => { error = caught; });
  ws.on('message', body => messages.push(JSON.parse(body.toString())));
  function wait(description, predicate, start = 0) {
    return until(description, () => {
      if (error) throw error;
      return messages.slice(start).find(predicate);
    });
  }
  const send = value => ws.send(JSON.stringify(value));
  try {
    await wait('peer config ' + id, event => event.type === 'hub.config');
    send({ type: 'client.receiver-policy', policyRevision: 1,
      policy: { allowedSourceDeviceIds: [], blockedSourceDeviceIds: [], blockedSourceIps: [] } });
    await wait('peer policy ' + id, event => event.type === 'hub.receiver-policy-updated' && event.policyRevision === 1);
    return { id, ws, messages, wait, send, close: () => ws.terminate() };
  } catch (error) {
    ws.terminate();
    throw error;
  }
}

// The forwarding socket is E2E-only. It observes WebSocket frame types and the
// client's application messages before the real Hub can suppress duplicates.
function frames(onFrame, onRequest) {
  let data = Buffer.alloc(0);
  let active = true;
  let handshaken = false;
  return chunk => {
    if (!active) return;
    data = Buffer.concat([data, chunk]);
    while (!handshaken) {
      const end = data.indexOf('\r\n\r\n');
      if (end < 0) return;
      const headers = data.subarray(0, end).toString('ascii');
      data = data.subarray(end + 4);
      if (!/(?:^|\r\n)upgrade:\s*websocket(?:\r\n|$)/i.test(headers)) {
        // Client REST calls here use bodyless GET / DELETE, including on reused sockets.
        if (onRequest && /^(GET|DELETE) /.test(headers)) {
          onRequest(headers.split(' ', 2)[1]);
          continue;
        }
        active = false;
        data = Buffer.alloc(0);
        return;
      }
      handshaken = true;
    }
    while (active && data.length >= 2) {
      const masked = (data[1] & 0x80) !== 0;
      let length = data[1] & 0x7f, start = 2;
      if (length === 126) {
        if (data.length < 4) break;
        length = data.readUInt16BE(start);
        start += 2;
      } else if (length === 127) {
        if (data.length < 10) break;
        length = Number(data.readBigUInt64BE(start));
        start += 8;
      }
      const maskStart = start;
      if (masked) start += 4;
      if (data.length < start + length) break;
      const body = Buffer.from(data.subarray(start, start + length));
      if (masked) for (let i = 0; i < body.length; i++) body[i] ^= data[maskStart + i % 4];
      onFrame(data[0] & 15, Boolean(data[0] & 0x80), body);
      data = data.subarray(start + length);
    }
    if (!active) data = Buffer.alloc(0);
  };
}

export async function wireTap(port) {
  const sockets = new Set();
  const closeCodes = [];
  const updates = [];
  let historyRequests = 0;
  const forwarding = await localServer(client => {
    const server = createConnection({ host: '127.0.0.1', port });
    sockets.add(client);
    client.on('error', () => server.destroy());
    server.on('error', () => client.destroy());
    client.on('close', () => { sockets.delete(client); server.destroy(); });
    server.on('close', () => client.end());
    client.pipe(server);
    server.pipe(client);
    const fragments = [];
    client.on('data', frames((opcode, final, body) => {
      if (opcode !== 1 && opcode !== 0) return;
      fragments.push(body);
      if (!final) return;
      const message = JSON.parse(Buffer.concat(fragments).toString('utf8'));
      fragments.length = 0;
      if (message.type === 'clipboard.update') updates.push(message.clientEventId);
    }, path => {
      if (path.startsWith('/v1/history?')) historyRequests++;
    }));
    server.on('data', frames((opcode, _, body) => {
      if (opcode === 8 && body.length >= 2) closeCodes.push(body.readUInt16BE(0));
    }));
  });
  const disconnect = () => { for (const socket of sockets) socket.destroy(); };
  return { url: 'http://127.0.0.1:' + forwarding.address().port, updates, closeCodes, disconnect,
    get historyRequests() { return historyRequests; },
    close() { disconnect(); return new Promise(resolve => forwarding.close(resolve)); } };
}
