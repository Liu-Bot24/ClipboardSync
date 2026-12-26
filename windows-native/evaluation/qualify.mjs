import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { release, tmpdir } from 'node:os';
import { cp, lstat, mkdir, mkdtemp, open, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { setTimeout as sleep } from 'node:timers/promises';
import { Driver, get, localServer, openPeer, until, wireTap } from './transport.mjs';
import { fixture, sha256 } from './fixtures.mjs';

const project = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const [mode, testExecutable, nativeExecutable, benchmarkClient = 'all', benchmarkImages = 'png'] = process.argv.slice(2);
assert.ok(['e2e', 'benchmark'].includes(mode) && testExecutable && nativeExecutable);
assert.ok(['all', 'native', 'electron'].includes(benchmarkClient));
assert.ok(['png', 'mixed'].includes(benchmarkImages));
const out = join(project, 'windows-native', 'out');
await mkdir(out, { recursive: true });
const tempRoot = await realpath(tmpdir());
const directory = await mkdtemp(join(tempRoot, 'ClipboardSync-qualification-'));
const output = join(out, mode + '-' + new Date().toISOString().replace(/[:.]/g, '-') + '.json');
const idleMs = 60_000;
const idleTargetBytes = 60_000_000;
const result = {
  schema: 1, mode, startedUtc: new Date().toISOString(), node: process.version, windows: release(),
  status: 'running', checkpoints: [], benchmarks: [], clipboardFences: [], ownedJobsStopped: [],
};
const driver = new Driver(resolve(testExecutable), project);
const clipboard = (action, fields) => driver.clipboard(action, fields);
const checkpoint = async (name, details = {}) => {
  console.log(name);
  result.checkpoints.push({ name, ...details });
  await save();
};
function save() { return writeFile(output, JSON.stringify(result, null, 2) + '\n'); }
const argsFor = (...args) => args.map(arg => '"' + arg + '"').join(' ');

async function fence(label, run) {
  const before = await driver.call('observe');
  const record = { label, before };
  result.clipboardFences.push(record);
  try { return await run(); }
  finally {
    const after = await driver.call('observe');
    record.after = after;
    record.unchanged = before.sessionId === after.sessionId && before.sequence === after.sequence;
    record.initialProcessesStillRunning = before.processes.every(original => after.processes.some(
      current => current.pid === original.pid && current.name === original.name &&
        (original.started === null || current.started === original.started)));
    await save();
    assert.ok(record.unchanged, 'WinSta0 sequence changed during ' + label);
    assert.ok(record.initialProcessesStillRunning, 'A pre-existing client exited during ' + label);
  }
}

async function stop(pid, label) {
  await driver.call('stop', { pid });
  result.ownedJobsStopped.push({ pid, label });
}

async function withHub(tag, run) {
  const reservation = await localServer(null);
  const { port } = reservation.address();
  await new Promise(resolve => reservation.close(resolve));
  const url = 'http://127.0.0.1:' + port;
  const pid = await driver.call('spawn', {
    exe: process.execPath, args: argsFor(join(project, 'src', 'index.js')), workDir: project,
    env: { CLIPBOARD_HUB_HOST: '127.0.0.1', CLIPBOARD_HUB_PORT: String(port),
      CLIPBOARD_HUB_HISTORY_PATH: join(directory, tag + '-history.jsonl'), CLIPBOARD_HUB_TOKEN: '',
      CLIPBOARD_HUB_DUPLICATE_CONTENT_WINDOW_MS: '0' },
  });
  try {
    await until('real Hub startup', async () => {
      try { return await get(url, '/v1/config'); } catch { return false; }
    });
    return await run({ url, port });
  } finally { await stop(pid, 'node-' + tag); }
}

async function device(hub, id, after) {
  return until('registered device ' + id, async () => (await get(hub, '/v1/devices')).devices.find(
    item => item.deviceId === id && (!after || item.connectedAt > after)), 45_000);
}

async function startClient(config, kind = 'native', electronCopy) {
  const profile = join(directory, config.deviceId);
  await mkdir(profile, { recursive: true });
  await writeFile(join(profile, 'config.json'), JSON.stringify({ ...config, autoLaunch: false }));
  const exe = kind === 'native' ? resolve(nativeExecutable) : electronCopy;
  const args = kind === 'native' ? argsFor('--config', profile)
    : '--disable-background-networking --disable-component-update --no-first-run';
  const env = { CLIPBOARD_SYNC_USER_DATA_DIR: profile };
  return driver.call('spawn', { exe, args, workDir: dirname(exe), env });
}

async function peerSend(peer, data, targets) {
  const clientEventId = randomUUID();
  const start = peer.messages.length;
  peer.send({ type: 'clipboard.update', clientEventId, ...data, targetDeviceIds: targets });
  const ack = await peer.wait('real Hub stored ACK', message =>
    message.type === 'clipboard.ack' && message.clientEventId === clientEventId, start);
  assert.equal(ack.status, 'stored');
  return ack.id;
}

const text = content => ({ contentType: 'text/plain', encoding: 'utf8', content });
const image = async item => ({ contentType: item.type, encoding: 'base64', content: (await readFile(item.file)).toString('base64') });
const fileHash = item => clipboard('filePixels', { file: item.file, type: item.type });
const waitClipboard = expected => until('isolated clipboard update', async () => (await clipboard('read')) === expected);

async function sendLocalText(peer, client, value) {
  const index = peer.messages.length;
  await clipboard('setText', { text: value });
  return peer.wait('local text on ' + peer.id, event =>
    event.type === 'clipboard.update' && event.sourceDeviceId === client && event.content === value, index);
}

async function sendLocalImage(peer, client, item) {
  const index = peer.messages.length;
  await clipboard('setImage', { file: item.file, type: item.type });
  const sent = await peer.wait('local image on ' + peer.id, event =>
    event.type === 'clipboard.update' && event.sourceDeviceId === client && event.contentType === 'image/png', index);
  const bytes = Buffer.from(sent.content, 'base64');
  assert.equal(sha256(bytes), sent.sha256);
  const file = join(directory, 'wire.png');
  await writeFile(file, bytes);
  assert.equal(await fileHash({ file, type: 'image/png' }), await fileHash(item));
  return { id: sent.id, wireBytes: bytes.length };
}

async function runE2E() {
  await withHub('e2e', async ({ url, port }) => {
    const proxy = await wireTap(port);
    const peers = [];
    const add = async id => {
      const opened = await openPeer(url, id);
      peers.push(opened);
      return opened;
    };
    const run = async (id, settings, work) => {
      await clipboard('clear');
      const pid = await startClient({ hubUrl: proxy.url, deviceId: id, deviceName: id, ...settings });
      try {
        const registered = await device(url, id);
        await work(registered);
      } finally { await stop(pid, id); }
    };

    try {
      const peer = await add('allow-peer');
      const other = await add('blocked-peer');
      const media = await Promise.all([
        fixture(directory, 'small-alpha', [101, 65], 2134, 'image/png', true),
        fixture(directory, 'small-jpeg', [99, 69], 9977, 'image/jpeg'),
        fixture(directory, 'small-webp', [103, 67], 9554, 'image/webp'),
      ]);
      await run('native-e2e', {}, async registered => {
        const id = registered.deviceId;
        const inboundText = '对端中文 🧪\n第二行\r\n第三行';
        await peerSend(peer, text(inboundText));
        await waitClipboard(inboundText);
        const inbound = [];
        for (const item of media) {
          const eventId = await peerSend(peer, await image(item));
          await waitClipboard(await fileHash(item));
          inbound.push({ type: item.type, bytes: item.bytes, eventId });
        }
        await sleep(900);
        assert.equal(proxy.updates.length, 0, 'Remote clipboard changes echoed before any intentional local copy.');
        await checkpoint('Real Hub inbound Unicode and PNG/JPEG/WebP pixels', { inbound });
        const recovered = await driver.call('history', { hub: url, deviceId: id, id: inbound[0].eventId });
        assert.equal(recovered, media[0].sha256);
        await checkpoint('Evicted image recovered by ID and verified against exact bytes', { eventId: inbound[0].eventId });

        const beforeSend = proxy.historyRequests;
        assert.ok(beforeSend > 0, 'Expected an initial history fetch');
        await sendLocalText(peer, id, '原生中文 📋\n下一行\r\n末行');
        const outbound = [];
        // Windows clipboard images are published as PNG, including decoded JPEG and WebP.
        for (const item of media) outbound.push({ sourceType: item.type, ...(await sendLocalImage(peer, id, item)) });
        await sleep(800);
        assert.equal(proxy.updates.length, 4);
        assert.equal(new Set(proxy.updates).size, 4);
        assert.equal(proxy.historyRequests - beforeSend, 0, 'Stored ACKs for already echoed events refetched history');
        await checkpoint('Real Hub outbound Unicode and all three source images, zero wire echo', { outbound, outboundFrames: 4 });

        const before = (await device(url, id)).connectedAt;
        proxy.disconnect();
        const recoveredSocket = await device(url, id, before);
        await until('history refresh after reconnect', () => proxy.historyRequests > beforeSend);
        await peerSend(peer, text('TCP 恢复 🧪'));
        await waitClipboard('TCP 恢复 🧪');
        await checkpoint('Real Hub reconnect after TCP disconnect', { reconnected: recoveredSocket.connectedAt > before });
        const standIn = await add(id);
        let replacement;
        try {
          replacement = await device(url, id, recoveredSocket.connectedAt);
          await until('4000 on original native socket', () => proxy.closeCodes.includes(4000));
        } finally { standIn.close(); }
        await device(url, id, replacement.connectedAt);
        await peerSend(peer, text('4000 恢复 🧪'));
        await waitClipboard('4000 恢复 🧪');
        await sleep(650);
        assert.equal(proxy.updates.length, 4);
        await checkpoint('Real Hub 4000 close and native recovery', { verifiedCloseCode: 4000 });
      });

      await run('native-rules', { deviceRules: { 'allow-peer': { send: true, receive: true } },
        deviceRulesByIp: { '127.0.0.1': { send: false, receive: false } } }, async registered => {
        const id = registered.deviceId;
        // The allow-peer device rule overrides the loopback-IP rule.
        await peerSend(peer, text('允许接收'), [id]);
        await waitClipboard('允许接收');
        await peerSend(other, text('IP 拦截'), [id]);
        await sleep(600);
        assert.equal(await clipboard('read'), '允许接收');
        await peerSend(peer, text('指定给其他设备'), [other.id]);
        await sleep(600);
        assert.equal(await clipboard('read'), '允许接收');
        const before = other.messages.length;
        const sent = await sendLocalText(peer, id, 'IP 定向发送');
        assert.deepEqual(sent.targetDeviceIds, [peer.id]);
        await sleep(400);
        assert.ok(!other.messages.slice(before).some(event => event.id === sent.id));
        await checkpoint('IP block and device override in both directions, targeted delivery');
      });

      await run('native-ignore', { ignoredSourcePatterns: ['ClipboardSync.Tests'] }, async registered => {
        const id = registered.deviceId;
        const marker = proxy.updates.length;
        await clipboard('setText', { text: 'ignore owned write' });
        await sleep(1100);
        assert.equal(proxy.updates.length, marker);
        await peerSend(peer, text('忽略本机来源仍可接收'), [id]);
        await waitClipboard('忽略本机来源仍可接收');
        await sleep(500);
        assert.equal(proxy.updates.length, marker);
        await checkpoint('Ignore rule for isolated clipboard owner, positive control in unrestricted phase');
      });
      result.scope = {
        history: 'Production Core and Platform recovered history ID against the real Hub; no history UI action.',
      };
    } finally {
      for (const peer of peers) peer.close();
      await proxy.close();
    }
  });
}

async function copyElectron() {
  assert.ok(process.env.LOCALAPPDATA, 'LOCALAPPDATA is required to locate the installed Electron build.');
  const installed = join(process.env.LOCALAPPDATA, 'Programs', 'ClipboardSync');
  const destination = join(directory, 'electron-copy');
  const omit = new Set(['clipboard-sync.config.json', '.client-bootstrap.json']);
  await cp(installed, destination, { recursive: true, filter: async source =>
    !omit.has(basename(source).toLowerCase()) && !(await lstat(source)).isSymbolicLink() });
  const archive = await open(join(destination, 'resources', 'app.asar'), 'r');
  let packageVersion;
  try {
    const prefix = Buffer.alloc(16);
    assert.equal((await archive.read(prefix, 0, prefix.length, 0)).bytesRead, prefix.length);
    const length = prefix.readUInt32LE(12);
    assert.ok(length > 1 && length <= 32 * 1024 * 1024, 'Invalid ASAR header size');
    const body = Buffer.alloc(length);
    assert.equal((await archive.read(body, 0, length, 16)).bytesRead, length);
    const header = JSON.parse(body.toString('utf8'));
    const pending = [header];
    while (pending.length) {
      for (const [name, entry] of Object.entries(pending.pop().files || {})) {
        assert.ok(!omit.has(name.toLowerCase()), 'The packaged app contains a bootstrap config');
        if (entry.files) pending.push(entry);
      }
    }
    const manifest = header.files['package.json'];
    assert.ok(manifest && manifest.size > 0 && manifest.size <= 128 * 1024);
    const packageJson = Buffer.alloc(manifest.size);
    const manifestOffset = 8 + prefix.readUInt32LE(4) + Number(manifest.offset);
    assert.equal((await archive.read(packageJson, 0, packageJson.length, manifestOffset)).bytesRead, packageJson.length);
    packageVersion = JSON.parse(packageJson.toString('utf8')).version;
  } finally { await archive.close(); }
  const exe = join(destination, 'ClipboardSync.exe');
  const payload = await readFile(exe);
  assert.ok(payload.subarray(0, 2).equals(Buffer.from('MZ')));
  return { exe, sha256: sha256(payload), packageVersion };
}

async function sample(pid, kind) {
  const value = await until('client job process metrics', async () => {
    const observation = await driver.call('sample', { pid });
    return observation.stableProcessList ? observation : false;
  }, 2500);
  assert.ok(value.processes.some(process => process.pid === pid), kind + ' main process exited');
  if (kind === 'native') assert.equal(value.processes.length, 1);
  if (kind === 'electron') assert.ok(value.processes.length > 1, 'Electron job has no descendants');
  return value;
}

async function idle(pid, kind, offsets) {
  const origin = performance.now();
  const initial = await sample(pid, kind);
  const samples = [{ elapsedMs: 0, ...initial }];
  for (const elapsed of offsets) {
    await sleep(Math.max(0, origin + elapsed - performance.now()));
    const state = await sample(pid, kind);
    samples.push({ elapsedMs: performance.now() - origin, ...state });
  }
  const final = samples.at(-1);
  const cpuMs = final.cpuMs - initial.cpuMs;
  return { samples, final, cpuMs, oneCorePercent: 100 * cpuMs / final.elapsedMs };
}

async function runBenchmarks() {
  result.method = { idleMs, idleTargetBytes, benchmarkImages, postWorkloadSamplesMs: [0, 5000, 15000, 30000, 60000],
    memory: 'Sum of Windows job live-process working set and private bytes. Shared working set pages can be counted per process.',
    cpu: 'Job-wide kernel+user CPU, including descendants that exit, as percentage of one logical core.',
    outboundImageFormat: 'Clipboard decodes fixture to native pixels and clients send PNG.' };
  const media = await Promise.all([
    fixture(directory, 'large-small', [920, 740], 125983, 'image/png'),
    fixture(directory, 'large-medium', [1450, 1150], 812821,
      benchmarkImages === 'mixed' ? 'image/webp' : 'image/png'),
    fixture(directory, 'large-big', [1750, 1500], 353441, 'image/png'),
  ]);
  for (const item of media) assert.ok(item.bytes >= 1_500_000 && item.bytes <= 10_000_000, 'Image fixture outside byte budget');
  result.fixtures = media.map(({ file, ...item }) => item);
  let copied;
  if (benchmarkClient !== 'native') {
    try {
      copied = await copyElectron();
      result.electron = { exeSha256: copied.sha256, packageVersion: copied.packageVersion };
    } catch (error) {
      result.electronSetupError = error.message;
      process.exitCode = 1;
    }
  }

  for (const kind of ['native', 'electron']) {
    if (benchmarkClient !== 'all' && kind !== benchmarkClient) continue;
    if (kind === 'electron' && !copied) continue;
    const record = { kind };
    result.benchmarks.push(record);
    await fence(kind + ' benchmark', () => withHub(kind, async ({ url }) => {
      const id = kind + '-bench';
      await clipboard('clear');
      const begin = performance.now();
      const pid = await startClient({ hubUrl: url, deviceId: id, deviceName: id }, kind, copied?.exe);
      let peer;
      try {
        await device(url, id);
        record.startupMs = performance.now() - begin;
        await checkpoint(kind + ' connected, measuring 60 seconds idle');
        record.before = await idle(pid, kind, [idleMs]);
        if (kind === 'native') record.meetsIdleWorkingSetTarget = record.before.final.workingSetBytes <= idleTargetBytes;
        await checkpoint(kind + ' idle measurement complete', { workingSetBytes: record.before.final.workingSetBytes });
        peer = await openPeer(url, kind + '-benchmark-peer');
        record.workload = [];
        for (const item of media) {
          const inbound = await peerSend(peer, await image(item), [id]);
          await waitClipboard(await fileHash(item));
          record.workload.push({ direction: 'inbound', type: item.type, bytes: item.bytes, id: inbound, sample: await sample(pid, kind) });
        }
        // Reverse order so the first intentional local copy differs from the last remote image.
        for (const item of [media[1], media[0], media[2]]) {
          const outbound = await sendLocalImage(peer, id, item);
          record.workload.push({ direction: 'outbound', type: item.type, bytes: item.bytes,
            ...outbound, sample: await sample(pid, kind) });
        }
        await checkpoint(kind + ' six large images transferred, measuring 60 seconds recovery');
        record.after = await idle(pid, kind, [5000, 15000, 30000, idleMs]);
        const history = (await get(url, '/v1/history?limit=150&deviceId=' + peer.id)).events;
        const actual = history.filter(event => event.sourceDeviceId === id).map(event => event.id).sort();
        const expected = record.workload.filter(item => item.direction === 'outbound').map(item => item.id).sort();
        assert.deepEqual(actual, expected);
        await checkpoint(kind + ' completed benchmark', { workingSetBytes: record.after.final.workingSetBytes });
      } finally {
        peer?.close();
        await stop(pid, id);
      }
    })).catch(error => {
      record.error = error.message;
      process.exitCode = 1;
      console.error(kind + ': ' + error.message);
    });
  }
}

const initial = await driver.call('observe').catch(error => {
  result.error = error.message;
  return null;
});
result.initialInteractive = initial;
try {
  if (!initial) throw new Error(result.error);
  result.isolatedDesktop = await driver.call('start');
  if (mode === 'e2e') await fence('real Node.js Hub E2E', runE2E);
  else await runBenchmarks();
  result.status = process.exitCode ? 'failed' : 'passed';
} catch (error) {
  result.status = 'failed';
  result.error = error.message;
  process.exitCode = 1;
  console.error(error.stack);
} finally {
  const cleanupErrors = [];
  try {
    if (result.isolatedDesktop) await clipboard('clear');
  } catch (error) { cleanupErrors.push(error.message); }
  try {
    await driver.call('shutdown');
  } catch (error) { cleanupErrors.push(error.message); }
  try {
    if (initial) {
      result.finalInteractive = await driver.call('observe');
      assert.equal(result.finalInteractive.sequence, initial.sequence, 'WinSta0 changed during qualification');
      assert.equal(result.finalInteractive.sessionId, initial.sessionId);
      assert.ok(initial.processes.every(original => result.finalInteractive.processes.some(
        current => current.pid === original.pid && current.name === original.name &&
          (original.started === null || current.started === original.started))), 'Pre-existing client exited');
    }
  } catch (error) {
    cleanupErrors.push(error.message);
  } finally {
    if (cleanupErrors.length) {
      result.cleanupErrors = cleanupErrors;
      result.status = 'failed';
      process.exitCode = 1;
    }
    await driver.close();
    try {
      assert.equal(await realpath(directory), directory);
      assert.equal(dirname(directory), tempRoot);
      await rm(directory, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
    } catch (error) {
      result.tempCleanupError = error.message;
      result.status = 'failed';
      process.exitCode = 1;
    }
    await save();
    console.log('JSON: ' + output);
  }
}
