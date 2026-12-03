import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { readFile, writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { join } from 'node:path';
import { crc32, deflateSync } from 'node:zlib';

const run = promisify(execFile);
export const sha256 = data => createHash('sha256').update(data).digest('hex');

function chunk(type, data) {
  const tag = Buffer.from(type);
  const bytes = Buffer.alloc(12 + data.length);
  bytes.writeUInt32BE(data.length, 0);
  tag.copy(bytes, 4);
  data.copy(bytes, 8);
  bytes.writeUInt32BE(crc32(data, crc32(tag)), 8 + data.length);
  return bytes;
}

function png(width, height, seed, transparent) {
  const stride = width * 4 + 1;
  const rows = Buffer.alloc(stride * height);
  let state = seed;
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      state ^= state << 13;
      state ^= state >>> 17;
      state ^= state << 5;
      const pixel = y * stride + 1 + x * 4;
      const alpha = transparent ? [0, 64, 128, 255][(x + y) % 4] : 255;
      if (alpha !== 0) {
        rows[pixel] = state & 255;
        rows[pixel + 1] = (state >>> 8) & 255;
        rows[pixel + 2] = (state >>> 16) & 255;
      }
      rows[pixel + 3] = alpha;
    }
  }
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8;
  header[9] = 6;
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), chunk('IHDR', header),
    chunk('IDAT', deflateSync(rows, { level: 3 })), chunk('IEND', Buffer.alloc(0))]);
}

export async function fixture(directory, name, dimensions, seed, type, transparent = false) {
  const source = join(directory, name + '.png');
  const [width, height] = dimensions;
  let data = png(width, height, seed, transparent);
  await writeFile(source, data);
  let file = source;
  if (type !== 'image/png') {
    file = join(directory, name + (type === 'image/jpeg' ? '.jpg' : '.webp'));
    const codec = type === 'image/jpeg' ? ['-q:v', '3', '-pix_fmt', 'yuvj444p'] : ['-c:v', 'libwebp', '-lossless', '1'];
    await run(process.env.CLIPBOARD_SYNC_FFMPEG || 'ffmpeg.exe',
      ['-hide_banner', '-loglevel', 'error', '-nostdin', '-protocol_whitelist', 'file', '-i', source,
        '-frames:v', '1', ...codec, file], { windowsHide: true, timeout: 45_000 });
    data = await readFile(file);
  }
  return { file, type, width, height, bytes: data.length, sha256: sha256(data) };
}
