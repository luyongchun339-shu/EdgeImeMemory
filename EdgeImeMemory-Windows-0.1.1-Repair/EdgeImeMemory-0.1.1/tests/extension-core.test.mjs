import test from 'node:test';
import assert from 'node:assert/strict';
import { hostFromUrl, validHost, normalizeMemories, normalizeCalibration, calibrationMethod, rawSample, canRemember } from '../extension/core.mjs';

const calibration = { zh: { conversion: 1025, open: 1 }, en: { conversion: 1024, open: 1 } };

test('website identity ignores paths, titles, query strings, and ports but keeps subdomains', () => {
  assert.equal(hostFromUrl('https://ChatGPT.com/c/private?token=secret#fragment'), 'chatgpt.com');
  assert.equal(hostFromUrl('https://chatgpt.com:8443/new'), 'chatgpt.com');
  assert.equal(hostFromUrl('https://www.overleaf.com/project/123'), 'www.overleaf.com');
  assert.equal(hostFromUrl('https://例子.测试/路径'), 'xn--fsqu00a.xn--0zwm56d');
  assert.equal(hostFromUrl('https://chatgpt.com./'), 'chatgpt.com');
});
test('internal, local, malformed and extension pages never become persisted website identities', () => {
  for (const url of ['edge://extensions', 'chrome-extension://abc/setup.html', 'file:///C:/x', 'about:blank', 'javascript:alert(1)', 'not a URL']) assert.equal(hostFromUrl(url), null);
  for (const host of ['a/b', 'a?x', 'user@host', 'chatgpt.com#secret', '__calibration__', 'foo_bar.local', 'a'.repeat(254)]) assert.equal(validHost(host), false);
});
test('Pinyin calibration uses conversion native bit when openStatus never changes', () => {
  assert.equal(calibrationMethod(calibration), 'conversion');
  assert.deepEqual(normalizeCalibration(calibration), calibration);
});
test('constant zero status cannot be accepted as successful English detection', () => {
  assert.equal(calibrationMethod({ zh: { conversion: 0, open: 0 }, en: { conversion: 0, open: 0 } }), null);
  assert.equal(normalizeCalibration({ zh: { conversion: 1024, open: 1 }, en: { conversion: 1024, open: 1 } }), null);
});
test('alternate open status calibration remains possible but invalid samples are rejected', () => {
  assert.equal(calibrationMethod({ zh: { conversion: 0, open: 1 }, en: { conversion: 0, open: 0 } }), 'open');
  for (const raw of [null, { conversion: -1, open: 0 }, { conversion: 1, open: 7 }, { conversion: 1, open: 0, layout: '0409' }, { conversion: '1', open: 1 }]) assert.equal(rawSample(raw), null);
});
test('persisted records contain only valid hostname, known mode and timestamp', () => {
  const clean = normalizeMemories({ 'chatgpt.com': { mode: 'zh', updatedAt: 42, title: 'secret' }, 'a/b': { mode: 'en' }, 'foo.com': { mode: 'unknown' }, 'bar.com': { mode: 'en' } });
  assert.deepEqual({ ...clean }, { 'chatgpt.com': { mode: 'zh', updatedAt: 42 }, 'bar.com': { mode: 'en', updatedAt: 0 } });
  assert.equal(Object.getPrototypeOf(clean), null);
});
test('memory updates require current generation, current site and trusted readable context', () => {
  const c = { seq: 8, host: 'chatgpt.com', active: true, editable: true, secure: false, composing: false, calibrating: false };
  const m = { seq: 8, host: 'chatgpt.com', mode: 'zh' };
  assert.equal(canRemember(c, m, true, calibration), true);
  assert.equal(canRemember(c, { ...m, seq: 7 }, true, calibration), false);
  assert.equal(canRemember(c, { ...m, host: 'overleaf.com' }, true, calibration), false);
  for (const change of [{ secure: true }, { composing: true }, { active: false }, { editable: false }, { calibrating: true }]) assert.equal(canRemember({ ...c, ...change }, m, true, calibration), false);
  assert.equal(canRemember(c, m, false, calibration), false);
  assert.equal(canRemember(c, m, true, null), false);
  assert.equal(canRemember(c, { ...m, mode: null }, true, calibration), false);
});
