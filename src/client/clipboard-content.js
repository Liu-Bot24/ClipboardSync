import { createHash } from 'node:crypto';

export function decodedBufferForEvent(event) {
  if (event.contentType === 'text/plain') {
    return Buffer.from(event.content, 'utf8');
  }
  return Buffer.from(event.content, 'base64');
}

export function hashEventPayload(event) {
  return createHash('sha256').update(decodedBufferForEvent(event)).digest('hex');
}

export function textSnapshot(text) {
  const content = text ?? '';
  const buffer = Buffer.from(content, 'utf8');
  return {
    type: 'clipboard.update',
    contentType: 'text/plain',
    encoding: 'utf8',
    content,
    byteLength: buffer.length,
    hash: createHash('sha256').update(buffer).digest('hex')
  };
}

export function imageSnapshot(pngBuffer) {
  const buffer = Buffer.isBuffer(pngBuffer) ? pngBuffer : Buffer.from(pngBuffer);
  const content = buffer.toString('base64');
  return {
    type: 'clipboard.update',
    contentType: 'image/png',
    encoding: 'base64',
    content,
    byteLength: buffer.length,
    hash: createHash('sha256').update(buffer).digest('hex')
  };
}

export function eventPreview(event, maxLength = 42) {
  if (event.contentType === 'text/plain') {
    const text = event.content;
    const prefixLength = Number.isSafeInteger(maxLength) && maxLength > 0 ? Math.max(128, 2 * maxLength) : text.length;
    let compact = text.slice(0, prefixLength).replace(/\s+/g, ' ').trim();
    // If whitespace consumed the prefix, the rest may still change the label.
    if (compact.length <= maxLength && prefixLength < text.length) compact = text.replace(/\s+/g, ' ').trim();
    return compact.length > maxLength ? `${compact.slice(0, maxLength - 1)}...` : compact || '(空文本)';
  }
  return '图片';
}
