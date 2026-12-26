import { execFileSync } from 'node:child_process';
import { X509Certificate, createPrivateKey } from 'node:crypto';
import { access, mkdir, readFile, writeFile } from 'node:fs/promises';
import { isIP } from 'node:net';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import QRCode from 'qrcode';
import { Devices } from './devices.js';

function endpoint(value) {
  const url = new URL(value);
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' ||
      url.hash || url.search || !/^[A-Za-z0-9.-]+$/.test(url.hostname)) throw new Error('请指定 HTTPS 主机和端口');
  return url;
}

export async function initialize(directory, address) {
  const url = endpoint(address);
  await mkdir(directory, { recursive: true, mode: 0o700 });
  if (process.platform === 'win32') {
    const sid = execFileSync('whoami.exe', ['/user', '/fo', 'csv', '/nh'], { encoding: 'utf8' }).match(/S-1-[0-9-]+/)[0];
    execFileSync('icacls.exe', [directory, '/inheritance:r', '/grant:r', '*' + sid + ':(OI)(CI)F', '*S-1-5-18:(OI)(CI)F']);
  }
  await new Devices(directory).ready();
  const key = join(directory, 'key.pem');
  const cert = join(directory, 'cert.pem');
  for (const path of [key, cert]) {
    if (await access(path).then(() => true, () => false)) throw new Error('证书目录已初始化，使用 qr 显示原配对码');
  }
  const altName = (isIP(url.hostname) ? 'IP:' : 'DNS:') + url.hostname;
  execFileSync('openssl', ['req', '-x509', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:prime256v1',
    '-nodes', '-sha256', '-days', '365', '-subj', '/CN=ClipboardSync', '-addext', 'subjectAltName=' + altName,
    '-addext', 'basicConstraints=critical,CA:FALSE', '-addext', 'extendedKeyUsage=serverAuth',
    '-config', '-', '-keyout', key, '-out', cert],
  { input: '[req]\ndistinguished_name=dn\n[dn]\n', stdio: 'pipe' });
  await writeFile(join(directory, 'origin'), url.origin, { flag: 'wx', mode: 0o600 });
}

export async function pairingInfo(directory) {
  const url = endpoint(await readFile(join(directory, 'origin'), 'utf8'));
  const cert = new X509Certificate(await readFile(join(directory, 'cert.pem')));
  if (!cert.checkPrivateKey(createPrivateKey(await readFile(join(directory, 'key.pem')))) ||
      !(isIP(url.hostname) ? cert.checkIP(url.hostname) : cert.checkHost(url.hostname)) ||
      Date.parse(cert.validTo) <= Date.now()) throw new Error('服务证书无效或已到期');
  return { v: 2, url: url.origin, pin: cert.fingerprint256.replaceAll(':', '').toLowerCase() };
}

async function main([command, value]) {
  const directory = resolve(process.env.CLIPBOARD_MOBILE_DIRECTORY || '/data/mobile');
  const devices = new Devices(directory);
  if (command === 'init') await initialize(directory, value);
  if (command === 'init') { console.log('Initialized HTTPS pairing'); return; }
  devices.ready();
  if (command === 'qr') {
    const info = await pairingInfo(directory);
    console.log(await QRCode.toString(JSON.stringify(info), { type: 'terminal', small: true }));
    console.log('在已配对电脑上核对设备并点允许。');
  } else if (command === 'list') {
    console.table(devices.list());
  } else if (command === 'trust') {
    const profile = JSON.parse(await readFile(value, 'utf8'));
    if (profile.pin !== (await pairingInfo(directory)).pin) throw new Error('Hub fingerprint mismatch');
    console.log('Paired', devices.trust(profile));
  } else if (command === 'revoke') {
    await devices.revoke(value);
    console.log('已撤销', value);
  } else throw new Error('init https://主机:8788 | qr | list | trust <公开设备文件> | revoke <设备 ID>');
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  process.umask(0o077);
  main(process.argv.slice(2)).catch(error => {
    console.error(error.code || error.message);
    process.exitCode = 1;
  });
}
