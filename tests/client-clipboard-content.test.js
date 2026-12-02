import assert from 'node:assert/strict';
import { test } from 'node:test';

import { eventPreview, hashEventPayload, imageSnapshot, textSnapshot } from '../src/client/clipboard-content.js';

test('textSnapshot creates utf8 clipboard update payload with stable hash', () => {
  const snapshot = textSnapshot('hello');

  assert.equal(snapshot.type, 'clipboard.update');
  assert.equal(snapshot.contentType, 'text/plain');
  assert.equal(snapshot.encoding, 'utf8');
  assert.equal(snapshot.content, 'hello');
  assert.equal(snapshot.byteLength, 5);
  assert.equal(snapshot.hash, hashEventPayload(snapshot));
});

test('imageSnapshot creates png base64 clipboard update payload with stable hash', () => {
  const snapshot = imageSnapshot(Buffer.from([1, 2, 3]));

  assert.equal(snapshot.contentType, 'image/png');
  assert.equal(snapshot.encoding, 'base64');
  assert.equal(snapshot.content, 'AQID');
  assert.equal(snapshot.byteLength, 3);
  assert.equal(snapshot.hash, hashEventPayload(snapshot));
});

test('eventPreview keeps menu labels compact', () => {
  assert.equal(eventPreview({ contentType: 'text/plain', content: 'one\n two   three' }), 'one two three');
  assert.equal(eventPreview({ contentType: 'image/png', content: 'AQID', byteLength: 3 }), '图片');
});

// 7ff42e8 introduced these preview semantics; 0251ceb caches the resulting history UI.
test('bounded previews equal full whitespace normalization over sizes and Unicode boundaries', () => {
  const pieces = ['x', '📋', '\ud800', '\u00a0\r\n', '\t', '\u3000', '汉字', ' '.repeat(137)];
  for (let seed = 0; seed < 96; seed++) {
    const text = Array.from({ length: seed + 1 }, (_, i) => pieces[(i * 3 + seed) % pieces.length]).join('');
    const compact = text.replace(/\s+/g, ' ').trim();
    for (const limit of [-1, 0, 1, 2, 2.5, 42, 64, 127, 129, Infinity, NaN]) {
      const expected = compact.length > limit ? compact.slice(0, limit - 1) + '...' : compact || '(空文本)';
      assert.equal(eventPreview({ contentType: 'text/plain', content: text }, limit), expected);
    }
  }
});
