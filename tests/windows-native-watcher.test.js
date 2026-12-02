import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { test } from 'node:test';

import { parseWatcherLine } from '../src/client/windows-foreground-watcher.js';
import { compilerArguments, ensureNativeWatcher, frameworkDirectory } from '../src/client/windows-native-watcher.js';

function fakeSystemRoot(root) {
  const framework = join(root, 'Microsoft.NET', 'Framework64', 'v4.0.30319');
  mkdirSync(framework, { recursive: true });
  writeFileSync(join(framework, 'csc.exe'), '');
  return framework;
}

test('ensureNativeWatcher compiles once per source and reuses the cached helper', async () => {
  const root = mkdtempSync(join(tmpdir(), 'native-watcher-'));
  try {
    const framework = fakeSystemRoot(root);
    const sourcePath = join(root, 'watcher.cs');
    writeFileSync(sourcePath, 'class A {}');
    const cacheDir = join(root, 'cache');
    const calls = [];
    const execFileImpl = (file, args, options, callback) => {
      calls.push({ file, args, options });
      writeFileSync(args.find((arg) => arg.startsWith('/out:')).slice(5), 'exe');
      callback(null, '', '');
    };
    const first = await ensureNativeWatcher({ cacheDir, sourcePath, systemRoot: root, execFileImpl });
    assert.match(first, /foreground-watcher-[0-9a-f]{16}\.exe$/);
    assert.equal(existsSync(first), true);
    assert.equal(calls.length, 1);
    assert.equal(calls[0].file, join(framework, 'csc.exe'));
    assert.equal(calls[0].options.windowsHide, true);
    assert.deepEqual(readdirSync(cacheDir), [first.split(/[\\/]/).at(-1)]);

    assert.equal(await ensureNativeWatcher({ cacheDir, sourcePath, systemRoot: root, execFileImpl }), first);
    assert.equal(calls.length, 1);

    writeFileSync(sourcePath, 'class B {}');
    const second = await ensureNativeWatcher({ cacheDir, sourcePath, systemRoot: root, execFileImpl });
    assert.notEqual(second, first);
    assert.equal(existsSync(first), false);
    assert.equal(calls.length, 2);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('ensureNativeWatcher returns null without a compiler or when compilation fails', async () => {
  const root = mkdtempSync(join(tmpdir(), 'native-watcher-'));
  try {
    const sourcePath = join(root, 'watcher.cs');
    writeFileSync(sourcePath, 'class A {}');
    const cacheDir = join(root, 'cache');
    assert.equal(await ensureNativeWatcher({ cacheDir, sourcePath, systemRoot: join(root, 'missing') }), null);
    fakeSystemRoot(root);
    const errors = [];
    const failing = (file, args, options, callback) => callback(new Error('csc failed'), 'error CS1002', '');
    assert.equal(await ensureNativeWatcher({ cacheDir, sourcePath, systemRoot: root, execFileImpl: failing, onError: (error) => errors.push(error) }), null);
    assert.match(errors[0].message, /CS1002/);
    assert.deepEqual(readdirSync(cacheDir), []);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('compilerArguments references the UI Automation assemblies next to csc', () => {
  const args = compilerArguments('C:\\fw', 'C:\\in.cs', 'C:\\out.exe');
  assert.ok(args.includes('/reference:C:\\fw/WPF/UIAutomationClient.dll') || args.some((arg) => /UIAutomationClient\.dll$/.test(arg)));
  assert.equal(args.at(-1), 'C:\\in.cs');
  assert.ok(args.includes('/out:C:\\out.exe'));
});

const realCompiler = process.platform === 'win32' ? frameworkDirectory() : null;

test('the native helper compiles with the Windows .NET compiler and answers requests until stdin closes', { skip: !realCompiler && 'needs the Windows .NET Framework compiler' }, async () => {
  const cacheDir = mkdtempSync(join(tmpdir(), 'native-watcher-real-'));
  try {
    const errors = [];
    const executable = await ensureNativeWatcher({ cacheDir, onError: (error) => errors.push(error.message) });
    assert.ok(executable, errors.join('\n'));
    const child = spawn(executable, ['60000'], { windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] });
    const lines = createInterface({ input: child.stdout });
    const samples = [];
    const answered = new Promise((resolve) => lines.on('line', (line) => {
      const sample = parseWatcherLine(line);
      assert.ok(sample, `unparseable line: ${line}`);
      samples.push(sample);
      if (sample.requestId >= 7) resolve();
    }));
    child.stdin.write('3\n7\n');
    await answered;
    const exited = new Promise((resolve) => child.once('exit', resolve));
    child.stdin.end();
    assert.equal(await exited, 0);
    assert.equal(samples.at(-1).requestId, 7);
    assert.equal(samples.at(-1).source?.platform ?? 'win32', 'win32');
  } finally {
    rmSync(cacheDir, { recursive: true, force: true });
  }
});
