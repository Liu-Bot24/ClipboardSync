import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';

const stable = /^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;

function compare(a, b) {
  return a[0] - b[0] || a[1] - b[1] || a[2] - b[2];
}

export function checkReleaseVersion(version, tags, tag = 'v' + version) {
  const candidate = stable.exec(tag);
  if (!candidate || tag !== 'v' + version) {
    throw new Error('Release tag must match the product version v' + version);
  }
  const releases = tags.map(name => stable.exec(name)).filter(Boolean)
    .map(match => match.slice(1).map(Number)).sort(compare);
  const latest = releases.at(-1);
  if (!latest) throw new Error('No stable release tag found on origin. Check the remote before publishing.');
  if (compare(candidate.slice(1).map(Number), latest) <= 0) {
    throw new Error('Version ' + version + ' must be newer than v' + latest.join('.'));
  }
  return 'v' + latest.join('.');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = new URL('../', import.meta.url);
  const { version } = JSON.parse(readFileSync(new URL('package.json', root), 'utf8'));
  const output = execFileSync('git', ['ls-remote', '--refs', '--tags', 'origin', 'refs/tags/v*'], {
    cwd: root, encoding: 'utf8', timeout: 30_000,
    env: { ...process.env, GIT_TERMINAL_PROMPT: '0', GCM_INTERACTIVE: 'never' }
  });
  const tags = output.split(/\r?\n/).map(line => line.split('\trefs/tags/')[1]).filter(Boolean);
  const previous = checkReleaseVersion(version, tags, process.argv[2]);
  console.log('Verified release progression ' + previous + ' -> v' + version);
}
