import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { mkdtemp, rm, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import assert from 'node:assert/strict';
import sharp from 'sharp';
import { identity, desktop, request, scan, until } from './paired-peer.mjs';
import { createClipboardHubServer } from '../../src/server.js';
import { Devices } from '../devices.js';
import { initialize } from '../admin.js';

const [program, ...args] = process.argv.slice(2);
assert(program, 'Pass the compiled Interop executable');
const dir = await mkdtemp(join(tmpdir(), 'clipboard-swift-test-'));
const mobile = { host: '127.0.0.1', port: 0, directory: join(dir, 'tls') };
const admin = new Devices(mobile.directory);
let hub, client;
const peers = [];
try {
  await initialize(mobile.directory, 'https://127.0.0.1');
  const ca = await readFile(join(mobile.directory,'cert.pem'));
  const keys = [identity('mac-lab'),identity('pc-lab')];
  keys.forEach(key => admin.trust(key.profile));
  hub = await createClipboardHubServer({ host: '127.0.0.1', port: 0, historyPath: join(dir, 'history.jsonl'), mobile });
  await hub.listen();
  const port = String(hub.mobileAddress().port);
  const rest = (path,body) => request(hub.address().port,ca,'/v1/pair/'+path,keys[0],body);
  const info = await scan((await rest('invite',{})).qr);
  info.url += ':' + port;
  for (const key of keys) {
    const ws = await desktop(hub.address().port, ca, key);
    peers.push({send: event => ws.send(JSON.stringify(event)),messages:ws.messages,
      wait:(_,filter) => until(() => ws.messages.find(filter)),close:()=>ws.terminate()});
  }
  const [mac, pc] = peers;
  const png = (await sharp({create: { width: 25, height: 18, channels: 4, background: '#e4a013' }})
    .png().toBuffer()).toString('base64');
  mac.send({type:'clipboard.update', clientEventId:'mac1',contentType:'image/png',encoding:'base64', content:png});
  await mac.wait('image stored', m => m.type === 'clipboard.ack');
  pc.send({type:'clipboard.update', clientEventId:'pc1',contentType:'text/plain',encoding:'utf8', content:'desktop'});
  await pc.wait('text stored', m => m.type === 'clipboard.ack');

  client = spawn(program, args.map(a => a.replaceAll('{port}',port)), {
    stdio:['pipe','pipe','inherit'], timeout: 45000, windowsHide:true
  });
  const closed = once(client, 'close');
  const lines = createInterface({input:client.stdout});
  client.stdin.write(JSON.stringify(info) + '\n');
  let passed = false;
  for await (const line of lines) {
    if (line === 'delivered') {
      await mac.wait('image from iOS', m => m.sourceDeviceId?.startsWith('mobile-') && m.content === png);
      assert.deepEqual(mac.messages.filter(m => m.sourceDeviceId?.startsWith('mobile-')).map(m=>m.content), ['Swift 测试 🖥',png]);
      assert.ok(!pc.messages.some(m => m.sourceDeviceId?.startsWith('mobile-')));
      const phone = (await rest('list')).devices.find(d => d.mobile);
      await rest('revoke',{deviceId:phone.deviceId});
      client.stdin.write('revoked\n');
    } else if (line === 'passed') passed = true;
  }
  assert.equal((await closed)[0], 0);
  assert.ok(passed);
  console.log('Swift TLS pin / pairing / directed text + PNG / history / latest / revocation passed');
} finally {
  if (client && client.exitCode === null) client.kill();
  peers.forEach(peer => peer.close());
  await hub?.close();
  await rm(dir, { recursive: true, force: true });
}
