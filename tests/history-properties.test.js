import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';

import i18n from '../src/client/i18n.cjs';
import { receiverAllowsEvent, receiverPolicyFromSettings } from '../src/receive-policy.js';
import { isReceiveAllowed } from '../src/client/policy.js';
import { HistoryRefreshController } from '../src/client/async-state.js';
import { validateAsarEntries } from '../scripts/verify-package-artifacts.mjs';

// 2fd9416: English setup instructions once named controls in Chinese.
test('the connection instructions quote the actual controls in each UI language', async () => {
  for (const [language, path] of [['en', 'README.en.md'], ['zh-CN', 'README.md']]) {
    const markdown = await readFile(path, 'utf8');
    for (const key of ['connection.section', 'connection.token', 'status.connected']) {
      const label = i18n.t(language, key);
      assert.notEqual(label, key);
      assert.ok(markdown.includes('`' + label + '`'), path + ' missing ' + label);
    }
  }
});

// 80648bd: Electron chose the package name as its macOS profile folder.
test('native migration searches the Electron package profile before its historical aliases', async () => {
  const pkg = JSON.parse(await readFile('package.json', 'utf8'));
  const swift = await readFile('mac-native/Sources/ClipboardSync/AppModel.swift', 'utf8');
  const loop = swift.match(/for folder in \[([^\]]+)\]\s*\{\s*let directory = support\.appendingPathComponent\(folder/);
  assert.ok(loop, 'missing profile search loop');
  assert.deepEqual(Array.from(loop[1].matchAll(/"([^"]+)"/g), (match) => match[1]), [pkg.name, 'Clipboard Sync', 'ClipboardSync']);
});

// f879acb: build products of the native Swift client leaked into Electron archives.
test('both Electron package filters exclude every native subtree and keep its valid siblings', async () => {
  const pkg = JSON.parse(await readFile('package.json', 'utf8'));
  for (const platform of ['win', 'mac']) {
    const rules = Array.from(pkg.scripts['package:' + platform].matchAll(/--ignore='([^']+)'/g), (m) => new RegExp(m[1]));
    const excluded = (path) => rules.some((rule) => rule.test(path));
    for (const dir of ['', '/.build', '/Sources', '/nested/.build/release', '/Tests/with space']) {
      for (const file of ['', '/object.o', '/File.swift', '/ClipboardSync']) {
        assert.equal(excluded('/mac-native' + dir + file), true);
        assert.equal(excluded('/mac-native-helper' + dir + file), false);
        assert.throws(() => validateAsarEntries('probe', ['/mac-native' + dir + file]), /forbidden/);
      }
    }
  }
});

// 2f00320: stale asynchronous history must not overwrite newer state.
test('only the newest non-invalidated history read can publish in any completion order', async () => {
  const orders = [[0,1,2], [0,2,1], [1,0,2], [1,2,0], [2,0,1], [2,1,0]];
  for (const order of orders) for (const invalidation of [-1,0,1,2,3]) {
    const controller = new HistoryRefreshController();
    const finish = [], published = [];
    const pending = [0,1,2].map((value) => controller.refresh(
      () => new Promise((resolve) => { finish[value] = () => resolve(value); }),
      (v) => published.push(v)
    ));
    for (const [step, which] of order.entries()) {
      if (step === invalidation) controller.invalidate();
      finish[which]();
      await pending[which];
    }
    if (invalidation === 3) controller.invalidate();
    assert.deepEqual(published, invalidation === -1 || order.indexOf(2) < invalidation ? [2] : []);
  }
});

// 2f00320: matching ID and IP receive rules must agree in the Hub and Electron client.
test('complete remote rules agree with the destination and receive truth table', () => {
  const deviceId = 'receiver';
  for (const byId of [undefined,true,false]) for (const byIp of [undefined,true,false]) {
    for (const targets of [undefined,[],[deviceId],['other'],['other',deviceId]]) {
      const settings = { deviceId, deviceRules: byId === undefined ? {} : { sender: { receive: byId } },
        deviceRulesByIp: byIp === undefined ? {} : { '127.0.0.2': { receive: byIp } } };
      const event = { sourceDeviceId: 'sender', sourceIp: '127.0.0.2', targetDeviceIds: targets };
      const sourceAllowed = byId ?? byIp ?? true;
      assert.equal(receiverAllowsEvent(receiverPolicyFromSettings(settings), event, deviceId), sourceAllowed);
      assert.equal(isReceiveAllowed(event, settings), sourceAllowed && (!targets || targets.includes(deviceId)));
    }
  }
});

// A device rule that sets only one column must not hide the IP rule's other column:
// the Hub and the client have to reach the same receive decision for partial rules too.
test('partial device rules fall back to IP receive rules exactly as the Hub does', () => {
  const deviceId = 'receiver';
  const values = [undefined, true, false];
  for (const idSend of values) for (const idReceive of values) for (const ipReceive of values) for (const ipKeyReceive of values) {
    const idRule = {};
    if (idSend !== undefined) idRule.send = idSend;
    if (idReceive !== undefined) idRule.receive = idReceive;
    const deviceRules = { sender: idRule };
    if (ipKeyReceive !== undefined) deviceRules['127.0.0.2'] = { receive: ipKeyReceive };
    const settings = { deviceId, deviceRules,
      deviceRulesByIp: ipReceive === undefined ? {} : { '127.0.0.2': { receive: ipReceive } } };
    const event = { sourceDeviceId: 'sender', sourceIp: '127.0.0.2' };
    assert.equal(isReceiveAllowed(event, settings), receiverAllowsEvent(receiverPolicyFromSettings(settings), event, deviceId),
      JSON.stringify(settings));
  }
  const counterexample = { deviceId, deviceRules: { sender: { send: false } }, deviceRulesByIp: { '127.0.0.2': { receive: false } } };
  assert.equal(isReceiveAllowed({ sourceDeviceId: 'sender', sourceIp: '127.0.0.2' }, counterexample), false);
});
