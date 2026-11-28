import test from 'node:test';
import assert from 'node:assert/strict';

class Event {
  listeners = [];
  addListener(fn) { this.listeners.push(fn); }
  fire(...args) { for (const fn of this.listeners) fn(...args); }
}
const flush = () => new Promise(resolve => setImmediate(resolve));
let fixtureId = 0;

async function fixture(options = {}) {
  const sent = [], ports = [], saves = [];
  const state = {
    settings: { enabled: true, strategy: 'auto' },
    calibration: options.uncalibrated ? null : { zh: { conversion: 1025, open: 1 }, en: { conversion: 1024, open: 1 } },
    memories: { 'chatgpt.com': { mode: 'zh', updatedAt: 1 } }
  };
  const tabs = new Map([
    [1, { id: 1, windowId: 10, url: 'https://chatgpt.com/c/private?token=x', title: 'Research conversation', active: true, incognito: false }],
    [2, { id: 2, windowId: 10, url: 'https://www.overleaf.com/project/private', title: 'Project', active: false, incognito: false }],
    [3, { id: 3, windowId: 10, url: 'chrome-extension://test/setup.html', title: '网站输入法记忆 · 首次检查', active: false, incognito: false }]
  ]);
  const f = { sent, ports, saves, state, tabs, tabGetHook: null, diagRaw: { conversion: 1025, open: 1, layout: '0804' } };
  const runtime = {
    id: 'test', onMessage: new Event(), onInstalled: new Event(), onStartup: new Event(),
    getURL: path => `chrome-extension://test/${path}`, getManifest: () => ({ version: '0.1.1' }),
    connectNative: () => {
      const p = { onMessage: new Event(), onDisconnect: new Event(), disconnect() {}, postMessage(message) {
        sent.push(structuredClone(message));
        if (message.type === 'diagnostics') queueMicrotask(() => {
          const c = sent.findLast(x => x.type === 'context');
          p.onMessage.fire({ type: 'diagnostics', requestId: message.requestId, seq: c?.seq, code: c?.calibrating ? 'calibrating' : 'ready', raw: f.diagRaw, sampleAgeMs: 0 });
        });
      } };
      ports.push(p); return p;
    }
  };
  const chrome = {
    runtime,
    storage: { local: { get: async () => structuredClone(state), set: async value => { saves.push(structuredClone(value)); Object.assign(state, structuredClone(value)); } } },
    action: { setBadgeText: async () => {}, setBadgeBackgroundColor: async () => {} },
    alarms: { create() {}, onAlarm: new Event() },
    tabs: {
      onActivated: new Event(), onUpdated: new Event(), onRemoved: new Event(),
      get: async id => f.tabGetHook ? f.tabGetHook(id) : structuredClone(tabs.get(id)),
      query: async () => [...tabs.values()].filter(t => t.active).map(t => structuredClone(t)),
      sendMessage: async () => {}, create: async () => ({})
    },
    windows: { WINDOW_ID_NONE: -1, onFocusChanged: new Event(), get: async id => ({ id, focused: true, type: 'normal' }), getAll: async () => [{ id: 10, focused: true, type: 'normal' }] }
  };
  globalThis.chrome = chrome; f.chrome = chrome;
  await import(`../extension/background.js?fixture=${++fixtureId}`);
  await flush();
  ports[0].onMessage.fire({ type: 'hello', version: '0.1.1' });
  await flush();
  f.send = (message, sender = { id: 'test', tab: tabs.get(1), frameId: 0, documentId: 'doc1', url: tabs.get(1).url }) => new Promise(resolve => {
    runtime.onMessage.listeners[0](message, sender, resolve);
  });
  f.page = (args = {}, sender) => f.send({ type: 'page:state', documentToken: 'doc1', inputId: 1, eventId: 1, active: true, editable: true, secure: false, composing: false, quietMs: 500, ...args }, sender);
  f.ui = (type, args = {}) => f.send({ type, ...args }, { id: 'test', url: 'chrome-extension://test/setup.html' });
  f.native = message => ports[0].onMessage.fire(message);
  f.latestContext = () => sent.findLast(x => x.type === 'context');
  return f;
}

test('worker sends hostname-only context and does not rearm on heartbeat', async () => {
  const f = await fixture();
  await f.page();
  const first = f.latestContext();
  assert.equal(first.host, 'chatgpt.com'); assert.equal(first.desired, 'zh');
  assert.equal(first.url, undefined); assert.equal(first.title, 'Research conversation');
  await f.page({ eventId: 2 });
  assert.equal(f.latestContext().seq, first.seq);
  assert.equal(f.latestContext().token, first.token);
  assert.equal(f.sent.filter(x => x.type === 'context').length, 2);
});

test('only validated native remember changes persistent state; stale/unverified updates do not', async () => {
  const f = await fixture(); await f.page(); const c = f.latestContext();
  f.native({ type: 'remember', seq: c.seq - 1, host: c.host, mode: 'en' });
  f.native({ type: 'remember', seq: c.seq, host: 'evil.com', mode: 'en' });
  await flush(); assert.equal(f.state.memories['chatgpt.com'].mode, 'zh');
  f.native({ type: 'remember', seq: c.seq, host: c.host, mode: 'en' });
  await flush(); assert.equal(f.state.memories['chatgpt.com'].mode, 'en');
  assert.deepEqual(Object.keys(f.state.memories['chatgpt.com']).sort(), ['mode', 'updatedAt']);
  await f.page({ eventId: 2 }); assert.equal(f.latestContext().seq, c.seq);
  assert.equal(f.latestContext().desired, 'en');
});

test('fast tab switch invalidates before async old-tab query returns', async () => {
  const f = await fixture();
  let release;
  f.tabGetHook = id => id === 1 ? new Promise(resolve => { release = resolve; }) : Promise.resolve(structuredClone(f.tabs.get(id)));
  const old = f.page(); await flush();
  f.tabs.get(1).active = false; f.tabs.get(2).active = true;
  f.chrome.tabs.onActivated.fire({ tabId: 2, windowId: 10 });
  await f.page({ eventId: 1 }, { id: 'test', tab: f.tabs.get(2), frameId: 0, documentId: 'doc2', url: f.tabs.get(2).url });
  const newer = f.latestContext(); assert.equal(newer.host, 'www.overleaf.com');
  release({ ...f.tabs.get(1), active: true }); await old;
  assert.equal(f.latestContext().host, 'www.overleaf.com');
  assert.equal(f.latestContext().seq, newer.seq);
});

test('out-of-order focus samples cannot replace a newer composing or typing flag', async () => {
  const f = await fixture(); let first = true, release;
  f.tabGetHook = id => first ? (first = false, new Promise(resolve => { release = resolve; })) : Promise.resolve(structuredClone(f.tabs.get(id)));
  const slow = f.page({ eventId: 1, composing: false }); await flush();
  await f.page({ eventId: 2, composing: true, quietMs: 0 });
  release(structuredClone(f.tabs.get(1))); await slow;
  assert.equal(f.latestContext().composing, true); assert.equal(f.latestContext().quietMs, 0);
});

test('address-bar/page blur suspends and stale replies cannot pollute memory', async () => {
  const f = await fixture(); await f.page(); const c = f.latestContext();
  await f.page({ eventId: 2, active: false });
  assert.equal(f.sent.at(-1).type, 'suspend');
  f.native({ type: 'remember', seq: c.seq, host: c.host, mode: 'en' });
  await flush(); assert.equal(f.state.memories['chatgpt.com'].mode, 'zh');
});

test('password and composition observations are not stored', async () => {
  const f = await fixture();
  await f.page({ secure: true }); let c = f.latestContext();
  f.native({ type: 'remember', seq: c.seq, host: c.host, mode: 'en' });
  await f.page({ eventId: 2, secure: false, composing: true }); c = f.latestContext();
  f.native({ type: 'remember', seq: c.seq, host: c.host, mode: 'en' });
  await flush(); assert.equal(f.state.memories['chatgpt.com'].mode, 'zh');
});

test('websites cannot invoke privileged settings operations', async () => {
  const f = await fixture();
  const result = await f.send({ type: 'ui:clear' });
  assert.equal(result.ok, false); assert.ok(f.state.memories['chatgpt.com']);
});

test('setup captures fresh raw samples, rejects identical states, then commits distinct modes', async () => {
  const f = await fixture({ uncalibrated: true });
  f.tabs.get(1).active = false; f.tabs.get(3).active = true;
  const sender = { id: 'test', url: 'chrome-extension://test/setup.html' };
  await f.page({ tabId: 3 }, sender);
  assert.equal(f.latestContext().calibrating, true);
  assert.equal((await f.ui('ui:capture', { mode: 'zh' })).ok, true);
  assert.equal((await f.ui('ui:capture', { mode: 'en' })).ok, true);
  assert.equal((await f.ui('ui:commitCalibration')).ok, false);
  assert.equal(f.state.calibration, null);
  f.diagRaw = { conversion: 1024, open: 1, layout: '0804' };
  assert.equal((await f.ui('ui:capture', { mode: 'en' })).ok, true);
  assert.equal((await f.ui('ui:commitCalibration')).ok, true);
  assert.deepEqual(f.state.calibration, { zh: { conversion: 1025, open: 1 }, en: { conversion: 1024, open: 1 } });
  assert.equal(f.state.memories.__calibration__, undefined);
});
