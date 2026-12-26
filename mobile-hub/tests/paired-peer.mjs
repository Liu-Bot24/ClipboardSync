import { X509Certificate, createHash, generateKeyPairSync, randomUUID, sign } from 'node:crypto';
import https from 'node:https';
import WebSocket from 'ws';
import { once } from 'node:events';
import { setTimeout as delay } from 'node:timers/promises';
import sharp from 'sharp';
import jsQR from 'jsqr';

export function identity(deviceId = 'mobile-' + randomUUID(), format = 'raw') {
  const keys = generateKeyPairSync('ec', {namedCurve:'prime256v1'});
  const {x,y} = keys.publicKey.export({format:'jwk'});
  const publicKey = Buffer.concat([Buffer.from([4]),Buffer.from(x,'base64url'),Buffer.from(y,'base64url')]).toString('base64');
  const profile = {deviceId, deviceName:deviceId, publicKey};
  return {profile, authorization(method, path, body, ca) {
    const ts = Date.now().toString();
    const nonce = randomUUID();
    const pin = createHash('sha256').update(new X509Certificate(ca).raw).digest('hex');
    const text = ['ClipboardSync/1',pin,deviceId,ts,nonce,method,path,createHash('sha256').update(body).digest('hex')].join('\n');
    const signature = sign('sha256',Buffer.from(text),{key:keys.privateKey,dsaEncoding:format === 'raw' ? 'ieee-p1363' : 'der'});
    return 'Device ' + [deviceId,ts,nonce,format,signature.toString('base64')].join(':');
  }};
}

export function request(port,ca,path,client,body,method = body ? 'POST' : 'GET',authorization) {
  const raw = body ? JSON.stringify(body) : '';
  const auth = authorization ?? client?.authorization(method,path,raw,ca);
  return new Promise((resolve,reject) => {
    const req = https.request('https://127.0.0.1:' + port + path, {ca,agent:false,method,
      headers:{'Content-Type':'application/json',...(auth ? {Authorization:auth} : {})}}, res => {
      let data = '';
      res.setEncoding('utf8').on('data', b => { data += b; });
      res.on('end', () => resolve({status:res.statusCode,...JSON.parse(data),httpStatus:res.statusCode}));
    });
    req.on('error',reject);
    req.end(raw);
  });
}

export async function desktop(port,ca,client,claimedId=client.profile.deviceId) {
  const path = '/v1/ws?deviceId=' + claimedId;
  const ws = new WebSocket('wss://127.0.0.1:' + port + path, {
    ca,headers:{ Authorization:client.authorization('GET',path,'',ca) }
  });
  ws.messages = [];
  ws.on('message', data => ws.messages.push(JSON.parse(data)));
  await once(ws,'open');
  return ws;
}

export async function until(predicate) {
  for (let i=0;i<160;i++) {
    const item = predicate();
    if (item) return item;
    await delay(25);
  }
  throw new Error('Timed out waiting for peer');
}

export async function scan(data) {
  const {data:bytes,info} = await sharp(Buffer.from(data,'base64')).ensureAlpha().raw().toBuffer({resolveWithObject:true});
  return JSON.parse(jsQR(new Uint8ClampedArray(bytes),info.width,info.height).data);
}
