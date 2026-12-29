import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { checkReleaseVersion } from '../scripts/check-release-version.mjs';

const read = path => readFileSync(new URL('../' + path, import.meta.url), 'utf8');
const json = path => JSON.parse(read(path));

test('Hub, desktop apps and mobile apps use the same public version', () => {
  const version = json('package.json').version;
  assert.match(version, /^\d+\.\d+\.\d+$/);
  for (const prefix of ['', 'mobile-hub/']) {
    const lock = json(prefix + 'package-lock.json');
    assert.equal(json(prefix + 'package.json').version, version, prefix + 'package.json');
    assert.equal(lock.version, version, prefix + 'lock version');
    assert.equal(lock.packages[''].version, version, prefix + 'locked root');
  }
  // Build counters are platform-specific and can advance separately.
  const win = read('windows-native/src/UI/AssemblyInfo.cs');
  assert.equal(win.match(/AssemblyInformationalVersion\("([^"]+)"\)/)?.[1], version, 'Windows');
  for (const kind of ['AssemblyVersion', 'AssemblyFileVersion']) {
    const value = win.match(new RegExp(kind + '\\("([^"]+)"\\)'))?.[1];
    assert.equal(value?.split('.').slice(0, 3).join('.'), version, kind);
  }
  const mac = read('mac-native/Resources/Info.plist');
  assert.equal(mac.match(/<key>CFBundleShortVersionString<\/key>\s*<string>([^<]+)<\/string>/)?.[1], version, 'macOS');
  const android = read('android-native/app/build.gradle');
  assert.equal(android.match(/\bversionName\s+['"]([^'"]+)['"]/)?.[1], version, 'Android');
  const ios = read('ios-native/ClipboardSyncMobile.xcodeproj/project.pbxproj');
  const versions = Array.from(ios.matchAll(/\bMARKETING_VERSION\s*=\s*([^;\s]+)\s*;/g), m => m[1]);
  assert.ok(versions.length >= 2, 'Expected both iOS app and share extension version settings');
  for (const n of versions) assert.equal(n, version, 'iOS');
});

test('a new release needs a matching tag newer than every published stable version', () => {
  const tags = ['v0.4.0', 'android-v0.4.0', 'v0.3.0', 'v0.5.0-rc.1'];
  assert.equal(checkReleaseVersion('0.4.1', tags, 'v0.4.1'), 'v0.4.0');
  assert.equal(checkReleaseVersion('0.5.0', tags), 'v0.4.0');
  assert.throws(() => checkReleaseVersion('0.4.0', tags), /newer/);
  assert.throws(() => checkReleaseVersion('0.3.9', tags), /newer/);
  assert.throws(() => checkReleaseVersion('0.4.9', [...tags, 'v0.4.10']), /newer/);
  assert.throws(() => checkReleaseVersion('0.4.1', tags, 'v0.4.0'), /match/);
  assert.throws(() => checkReleaseVersion('0.4.1', ['android-v0.4.0']), /No stable/);
});
