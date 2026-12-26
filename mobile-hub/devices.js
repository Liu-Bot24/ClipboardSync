import { X509Certificate, createHash, createPublicKey, randomBytes, randomInt, randomUUID, verify } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, readFileSync, readdirSync, renameSync, unlinkSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const idPattern = /^[A-Za-z0-9_.-]{1,64}$/;
export const isMobile = id => /^mobile-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(id);
const digest = data => createHash('sha256').update(data).digest('hex');
const lifetime = 120_000;

export class MobileError extends Error {
  constructor(status, code) {
    super(code);
    this.status = status;
  }
}

function decodeKey(value) {
  if (typeof value !== 'string' || value.length !== 88) throw new MobileError(400, 'invalid_public_key');
  const point = Buffer.from(value, 'base64');
  if (point.length !== 65 || point[0] !== 4 || point.toString('base64') !== value) throw new MobileError(400, 'invalid_public_key');
  try {
    return createPublicKey({format:'jwk', key: {
      kty:'EC', crv:'P-256', x:point.subarray(1,33).toString('base64url'), y:point.subarray(33).toString('base64url')
    }});
  } catch { throw new MobileError(400, 'invalid_public_key'); }
}

function validate({deviceId, deviceName, publicKey}) {
  if (typeof deviceId !== 'string' || !idPattern.test(deviceId) || typeof deviceName !== 'string' ||
      !deviceName.trim() || deviceName.length > 80 || /[\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/u.test(deviceName))
    throw new MobileError(400, 'invalid_device');
  decodeKey(publicKey);
}

// The only persistent enrollment data on the server are public identities.
// Approval and revocation are serialized on the event loop. No shared passwords.
export class Devices {
  constructor(directory, now = Date.now) {
    this.directory = join(directory, 'identities');
    this.certificate = join(directory, 'cert.pem');
    this.now = now;
    this.requests = new Map();
    this.invites = new Map();
    this.used = new Map();
    this.approved = new Map();
    this.onChange = () => {};
  }

  ready() {
    mkdirSync(this.directory, { recursive:true, mode:0o700 });
    chmodSync(this.directory, 0o700);
    this.reload();
  }

  reload() {
    const next = new Map();
    for (const name of readdirSync(this.directory)) {
      if (!/^[0-9a-f]{64}\.json$/.test(name)) continue;
      const record = JSON.parse(readFileSync(join(this.directory, name), 'utf8'));
      validate(record);
      if (name !== digest(record.deviceId) + '.json') throw new Error('invalid device registry');
      next.set(record.deviceId, record);
    }
    const previous = this.approved;
    this.approved = next;
    for (const [id, old] of previous) {
      if (next.get(id)?.publicKey !== old.publicKey) {
        this.invites.delete(id);
        this.onChange(id);
      }
    }
    for (const id of next.keys()) if (!previous.has(id)) this.onChange();
  }

  list() {
    return Array.from(this.approved.values(), ({deviceId,deviceName,created}) => ({
      deviceId, deviceName, created, mobile:isMobile(deviceId)
    }));
  }

  pending() {
    this.prune();
    return Array.from(this.requests.values(), ({deviceId, deviceName, code, requestId}) => ({
      deviceId, deviceName, code, requestId, mobile:isMobile(deviceId)
    }));
  }

  prune() {
    const now = this.now();
    for (const [id, r] of this.requests) if (now >= r.expires) this.requests.delete(id);
    for (const [id, r] of this.invites) if (now >= r.expires) this.invites.delete(id);
    for (const [key, end] of this.used) if (now >= end) this.used.delete(key);
  }

  trust({deviceId, deviceName, publicKey}) {
    validate({deviceId, deviceName, publicKey});
    if (this.approved.size >= 64) throw new MobileError(409,'device_limit');
    const file = join(this.directory, digest(deviceId) + '.json');
    if (existsSync(file)) throw new MobileError(409,'already_paired');
    const record = {deviceId, deviceName, publicKey, created:this.now()};
    const temp = file + '.' + randomUUID();
    writeFileSync(temp, JSON.stringify(record), {mode:0o600, flag:'wx'});
    renameSync(temp, file);
    this.approved.set(deviceId, record);
    this.requests.delete(deviceId);
    this.onChange();
    return deviceId;
  }

  revoke(id) {
    if (!this.approved.has(id)) throw new MobileError(404,'not_found');
    unlinkSync(join(this.directory, digest(id) + '.json'));
    this.approved.delete(id);
    this.invites.delete(id);
    this.onChange(id);
  }

  invite(id) {
    if (!this.approved.has(id) || isMobile(id)) throw new MobileError(403, 'forbidden');
    const invite = randomBytes(24).toString('base64url');
    this.invites.set(id, {hash:digest(invite), expires:this.now()+lifetime});
    return invite;
  }

  request(request, data, raw, mobile) {
    validate(data);
    const { deviceId, deviceName, publicKey, invite } = data;
    if (isMobile(deviceId) !== mobile) throw new MobileError(400,'invalid_role');
    this.authenticate(request, mobile, raw, data);
    const active = this.approved.get(deviceId);
    if (active) {
      if (active.publicKey === publicKey) return {deviceId, paired:true};
      throw new MobileError(409,'already_paired');
    }
    this.prune();
    if (invite !== undefined) {
      if (!mobile || typeof invite !== 'string') throw new MobileError(403,'invalid_invite');
      const hash = digest(invite);
      const owner = [...this.invites].find(([, slot]) => slot.hash === hash)?.[0];
      if (!owner) throw new MobileError(410,'expired_invite');
      this.invites.delete(owner);
      this.trust(data);
      return {deviceId, paired:true};
    }
    let pending = this.requests.get(deviceId);
    if (!pending) {
      if (this.requests.size >= 24) throw new MobileError(429,'too_many_requests');
      pending = {deviceId,deviceName,publicKey,code:String(randomInt(10_000_000,100_000_000)),
        requestId:randomUUID(),expires:this.now()+300_000};
      this.requests.set(deviceId,pending);
    }
    if (pending.publicKey !== publicKey) throw new MobileError(409,'conflicting_request');
    return {deviceId, paired:false, code:pending.code};
  }

  decide(requestId, allow) {
    this.prune();
    const record = [...this.requests.values()].find(r => r.requestId === requestId);
    if (!record) throw new MobileError(404,'request_expired');
    if (allow) this.trust(record);
    this.requests.delete(record.deviceId);
  }

  authenticate(req, mobile, body = '', candidate = null) {
    this.pin ??= digest(new X509Certificate(readFileSync(this.certificate)).raw);
    const deny = new MobileError(401,'pairing_required');
    const header = req.headers.authorization || '';
    const match = /^Device ([A-Za-z0-9_.-]{1,64}):(\d{13}):([a-z0-9-]{32,48}):(raw|der):([A-Za-z0-9+/=]{80,104})$/.exec(header);
    if (!match) throw deny;
    const [,id,ts,nonce,format,proof] = match;
    const now = this.now();
    if (isMobile(id) !== mobile || Math.abs(now - Number(ts)) > lifetime) throw deny;
    const pending = this.requests.get(id);
    const record = candidate || this.approved.get(id) || pending;
    if (!record || record.deviceId !== id) throw deny;
    const key = id + ':' + nonce;
    if (this.used.has(key)) throw deny;
    const message = ['ClipboardSync/1', this.pin, id, ts, nonce, req.method, req.url, digest(body)].join('\n');
    const valid = verify('sha256', Buffer.from(message),
      { key:decodeKey(record.publicKey), dsaEncoding:format === 'raw' ? 'ieee-p1363' : 'der' },
      Buffer.from(proof,'base64'));
    if (!valid) throw deny;
    if (this.used.size >= 16384) throw new MobileError(429, 'slow_down');
    this.used.set(key, Number(ts)+lifetime+1);
    if (!candidate && !this.approved.has(id)) {
      if (pending && pending.expires > now) throw new MobileError(403,'pending');
      throw deny;
    }
    return id;
  }
}
