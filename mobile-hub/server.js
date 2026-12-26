import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import https from 'node:https';
import sharp from 'sharp';
import QRCode from 'qrcode';
import { pairingInfo } from './admin.js';
import { Devices, MobileError, isMobile } from './devices.js';
import { normalizeClipboardEvent, ValidationError } from '../src/event-validation.js';

const maxImage = 8 * 1024 * 1024;
const maxText = 1024 * 1024;
const maxPixels = 25_000_000;

function respond(res, status, value) {
  if (res.destroyed) return;
  const body = JSON.stringify(value);
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body), 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff' });
  res.end(body);
}

async function json(req, limit) {
  if (!/^application\/json(?:;|$)/i.test(req.headers['content-type'] || '')) throw new MobileError(415, 'json_required');
  if (Number(req.headers['content-length']) > limit) throw new MobileError(413, 'too_large');
  const chunks = [];
  let length = 0;
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    length += chunk.length;
    if (length > limit) throw new MobileError(413, 'too_large');
    chunks.push(chunk);
  }
  try {
    const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (body && typeof body === 'object' && !Array.isArray(body)) return {body, raw:Buffer.concat(chunks)};
  } catch {}
  throw new MobileError(400, 'invalid_json');
}

function image(event) {
  return sharp(Buffer.from(event.content, 'base64'), { limitInputPixels: maxPixels, failOn: 'error' });
}

function summary(event) {
  const { id, sourceDeviceId, contentType, byteLength, createdAt } = event;
  return { id, sourceDeviceId, contentType, byteLength, createdAt,
    ...(contentType === 'text/plain' ? { preview: event.content.slice(0, 140) } : {}) };
}

async function detail(event) {
  if (!event) throw new MobileError(404, 'not_found');
  const result = summary(event);
  if (event.contentType === 'text/plain') {
    if (Buffer.byteLength(event.content) > maxText) throw new MobileError(413, 'too_large');
    return { ...result, encoding: 'utf8', content: event.content };
  }
  if (event.content.length > Math.ceil(maxImage / 3) * 4) throw new MobileError(413, 'too_large');
  try {
    const meta = await image(event).metadata();
    if (!['png', 'jpeg', 'webp'].includes(meta.format)) throw new Error();
    return { ...result, encoding: 'base64', content: event.content };
  } catch { throw new MobileError(422, 'invalid_image'); }
}

export async function mobileServer(config, { store, desktopDevices, visible, publish, changed, maxPayloadBytes }) {
  const devices = new Devices(config.directory);
  devices.ready();
  devices.onChange = changed;
  const info = await pairingInfo(config.directory);
  const cert = await readFile(join(config.directory, 'cert.pem'));
  const key = await readFile(join(config.directory, 'key.pem'));
  const rate = new Map();
  function throttle(req) {
    const ip = req.socket.remoteAddress;
    const now = Date.now();
    for (const [key, slot] of rate) if (slot.end <= now) rate.delete(key);
    const slot = rate.get(ip) || { end: now + 60_000, count: 0 };
    if (++slot.count > 12 || rate.size > 256) throw new MobileError(429, 'slow_down');
    rate.set(ip, slot);
  }
  async function pairing(req, res, path, phone) {
    try {
      if (req.method === 'POST' && path === (phone ? '/v1/mobile/pair' : '/v1/pair/request')) {
        throttle(req);
        const {body,raw} = await json(req, 2048);
        const result = devices.request(req,body,raw,phone);
        return respond(res, result.paired ? 200 : 202, result);
      }
      if (phone) throw new MobileError(404, 'not_found');
      const input = req.method === 'POST' ? await json(req, 1024) : {body:{},raw:''};
      const id = devices.authenticate(req,false,input.raw);
      if (path === '/v1/pair/list' && req.method === 'GET') {
        return respond(res,200,{devices:devices.list(), pending:devices.pending()});
      }
      if (req.method !== 'POST') throw new MobileError(405,'method_not_allowed');
      const {action, requestId, deviceId} = input.body;
      if (path === '/v1/pair/invite') {
        const invite = devices.invite(id);
        const qr = await QRCode.toBuffer(JSON.stringify({...info,invite}), {width:460,margin:4});
        return respond(res,200,{qr:qr.toString('base64'),expiresIn:120});
      }
      if (path === '/v1/pair/cancel') devices.invites.delete(id);
      else if (path === '/v1/pair/decide' && (action === 'allow' || action === 'deny')) {
        devices.decide(requestId, action === 'allow');
      } else if (path === '/v1/pair/revoke' && deviceId !== id) devices.revoke(deviceId);
      else throw new MobileError(400,'invalid_action');
      respond(res,200,{ok:true});
    } catch (error) {
      if (!req.complete) res.setHeader('Connection','close');
      if (error instanceof MobileError) respond(res,error.status,{error:error.message});
      else respond(res,500,{error:'pairing_failed'});
    }
  }
  let busy = 0;
  let timer;
  const server = https.createServer({ cert, key, minVersion: 'TLSv1.2', requestTimeout: 30_000,
    headersTimeout: 10_000, keepAliveTimeout: 5_000 }, async (req, res) => {
    if (busy >= 8) {
      res.setHeader('Connection', 'close');
      respond(res, 503, { error: 'busy' });
      return;
    }
    busy++;
    let released = false;
    const release = () => { if (!released) { busy--; released = true; } };
    res.once('finish', release);
    res.once('close', release);
    try {
      const url = new URL(req.url, 'https://localhost');
      const path = url.pathname;
      if (path === '/v1/mobile/pair') return await pairing(req,res,path,true);
      const input = req.method === 'POST' ? await json(req,12*1024*1024) : {body:{},raw:''};
      const id = devices.authenticate(req, true, input.raw);
      if (req.method === 'GET' && path === '/v1/mobile/devices') {
        return respond(res, 200, { deviceId: id, devices: desktopDevices() });
      }
      if (req.method === 'POST' && path === '/v1/mobile/send') {
        const {body} = input;
        if (!body.clientEventId || !['text/plain', 'image/png'].includes(body.contentType) || !body.content) {
          throw new MobileError(400, 'invalid_event');
        }
        const targets = body.targetDeviceIds;
        if (targets !== undefined && (!Array.isArray(targets) || targets.length === 0 || targets.some(isMobile))) {
          throw new MobileError(400, 'invalid_targets');
        }
        const event = normalizeClipboardEvent({ ...body, type: 'clipboard.update' }, {
          sourceDeviceId: id,
          maxPayloadBytes: Math.min(maxPayloadBytes, body.contentType === 'text/plain' ? maxText : maxImage)
        });
        if (event.contentType === 'image/png') {
          try {
            const meta = await image(event).metadata();
            if (meta.format !== 'png' || (meta.pages || 1) !== 1) throw new Error();
            await image(event).resize(1, 1).toBuffer();
          } catch { throw new MobileError(422, 'invalid_image'); }
        }
        // A slow upload must not outlive revocation.
        if (!devices.approved.has(id)) throw new MobileError(401,'pairing_required');
        const result = await publish(event);
        return respond(res, 200, result);
      }
      if (req.method !== 'GET') throw new MobileError(405, 'method_not_allowed');
      const allowed = event => visible(id, event) && (!isMobile(event.sourceDeviceId) || event.sourceDeviceId === id);
      if (path === '/v1/mobile/latest') {
        const source = url.searchParams.get('sourceDeviceId');
        const [event] = store.recentWhere(1, e => !isMobile(e.sourceDeviceId) && (!source || source === e.sourceDeviceId) && allowed(e));
        return respond(res, 200, await detail(event));
      }
      if (path === '/v1/mobile/history') {
        const limit = Math.min(50, Math.max(1, Number.parseInt(url.searchParams.get('limit'), 10) || 30));
        const events = store.recentWhere(limit, allowed).reverse().map(summary);
        return respond(res, 200, { events });
      }
      const item = path.match(/^\/v1\/mobile\/items\/([a-zA-Z0-9._-]{1,128})(\/thumbnail)?$/);
      if (item) {
        const [event] = store.recentWhere(1, e => e.id === item[1] && allowed(e));
        if (!item[2]) return respond(res, 200, await detail(event));
        if (!event || !event.contentType.startsWith('image/')) throw new MobileError(404, 'not_found');
        if (event.content.length > Math.ceil(maxImage / 3) * 4) throw new MobileError(413, 'too_large');
        try {
          const data = await image(event).rotate().resize(144, 144, { fit: 'inside', withoutEnlargement: true }).png().toBuffer();
          return respond(res, 200, { content: data.toString('base64') });
        } catch { throw new MobileError(422, 'invalid_image'); }
      }
      throw new MobileError(404, 'not_found');
    } catch (error) {
      if (!req.complete) res.setHeader('Connection', 'close');
      if (error instanceof MobileError) respond(res, error.status, { error: error.message });
      else if (error instanceof ValidationError) respond(res, 400, { error: 'invalid_event' });
      else respond(res, 500, { error: 'internal_error' });
    }
  });
  server.maxConnections = 32;
  return {
    devices: () => devices.list().filter(d => d.mobile),
    tls: {cert,key,minVersion:'TLSv1.2'},
    desktop: req => devices.authenticate(req,false),
    paired: id => devices.approved.has(id),
    desktopName: id => devices.approved.get(id)?.deviceName,
    pairing,
    address: () => server.address(),
    async listen() {

      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(config.port, config.host, resolve);
      });
      timer = setInterval(() => {
        devices.prune();
        try { devices.reload(); } catch { console.error('Device registry unavailable'); }
      }, 2000);
      timer.unref();
    },
    async close() {
      clearInterval(timer);
      await new Promise(resolve => {
        server.close(resolve);
        server.closeAllConnections();
      });
    }
  };
}
