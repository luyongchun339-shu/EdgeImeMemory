import {
  hostFromUrl, validHost, isMode, normalizeSettings, normalizeCalibration,
  normalizeMemories, calibrationMethod, rawSample, canRemember, focusKey, STATUS_TEXT
} from './core.mjs';

const HOST = 'com.edgeimememory.host';
const SETUP_URL = chrome.runtime.getURL('setup.html');
const EXTENSION_VERSION = chrome.runtime.getManifest().version;
let settings = normalizeSettings(), calibration = null, memories = Object.create(null);
let port = null, connected = false, connectionError = '', hostVersion = '', lastHostError = null;
let seq = 0, context = null, candidate = null, knownTab = null, nativeStatus = null;
let lastRaw = null, lastRawAt = 0, retryTimer = null, retryDelay = 1500, writeQueue = Promise.resolve();
let captureSerial = 0;
const waitingDiagnostics = new Map();
const captured = { zh: null, en: null };

const loaded = chrome.storage.local.get(['settings', 'calibration', 'memories']).then(values => {
  settings = normalizeSettings(values.settings);
  calibration = normalizeCalibration(values.calibration);
  memories = normalizeMemories(values.memories);
});

function save(values) {
  writeQueue = writeQueue.catch(() => {}).then(() => chrome.storage.local.set(values));
  return writeQueue;
}

function post(message) {
  if (!port) return false;
  try { port.postMessage(message); return true; } catch { return false; }
}

function invalidate(reason = 'waiting_focus') {
  seq++;
  context = null;
  candidate = null;
  nativeStatus = { code: reason, seq };
  lastRaw = null;
  lastRawAt = 0;
  post({ type: 'suspend', seq });
  for (const [id, task] of waitingDiagnostics) {
    if (task.capture) { clearTimeout(task.timer); task.reject(new Error('输入焦点已改变。请再次点击检查输入框，再记录状态。')); waitingDiagnostics.delete(id); }
  }
  updateBadge();
  return seq;
}

function updateBadge() {
  let text = '', color = '#2563eb';
  if (!settings.enabled) { text = '停'; color = '#64748b'; }
  else if (!connected) { text = '!'; color = '#b45309'; }
  else if (!calibration) { text = '设'; color = '#b45309'; }
  else if (nativeStatus?.code === 'restore_failed' || nativeStatus?.code === 'unreadable') { text = '!'; color = '#b45309'; }
  else if (isMode(nativeStatus?.mode)) text = nativeStatus.mode === 'zh' ? '中' : '英';
  chrome.action.setBadgeText({ text }).catch(() => {});
  chrome.action.setBadgeBackgroundColor({ color }).catch(() => {});
}

function connect() {
  if (port) return;
  clearTimeout(retryTimer);
  invalidate('connecting');
  const freshPort = chrome.runtime.connectNative(HOST);
  port = freshPort;
  freshPort.onMessage.addListener(message => {
    if (port !== freshPort || !message || typeof message !== 'object') return;
    if (message.type === 'hello') {
      connected = true; connectionError = ''; lastHostError = null; hostVersion = String(message.version || ''); retryDelay = 1500;
      updateBadge(); probeActive(); return;
    }
    if (message.type === 'diagnostics') {
      const task = waitingDiagnostics.get(message.requestId);
      if (task) { clearTimeout(task.timer); waitingDiagnostics.delete(message.requestId); task.resolve(message); }
      return;
    }
    if (message.type === 'error') {
      lastHostError = { code: message.code || 'error', message: String(message.message || '') };
      nativeStatus = { code: message.code || 'error', message: String(message.message || ''), seq };
      updateBadge(); return;
    }
    if (!context || message.seq !== context.seq) return;
    if (message.type === 'status') {
      nativeStatus = message;
      if (message.raw && rawSample(message.raw)) { lastRaw = message.raw; lastRawAt = Date.now(); }
      updateBadge();
    } else if (message.type === 'remember' && canRemember(context, message, settings.enabled, calibration)) {
      const old = memories[message.host];
      if (!old || old.mode !== message.mode) {
        memories[message.host] = { mode: message.mode, updatedAt: Date.now() };
        const entries = Object.entries(memories);
        if (entries.length > 5000) {
          entries.sort((a, b) => a[1].updatedAt - b[1].updatedAt);
          delete memories[entries[0][0]];
        }
        save({ memories: { ...memories } }).catch(() => { nativeStatus = { code: 'storage_error', seq }; updateBadge(); });
      }
    }
  });
  freshPort.onDisconnect.addListener(() => {
    const error = chrome.runtime.lastError?.message || 'Native host disconnected';
    if (port !== freshPort) return;
    port = null; connected = false; connectionError = error;
    invalidate('disconnected');
    for (const task of waitingDiagnostics.values()) { clearTimeout(task.timer); task.reject(new Error('Windows 后台程序已断开，请先运行安装程序。')); }
    waitingDiagnostics.clear();
    retryTimer = setTimeout(connect, retryDelay);
    retryDelay = Math.min(30000, retryDelay * 2);
  });
}

async function probe(tabId) {
  try { await chrome.tabs.sendMessage(tabId, { type: 'ime:probe' }); } catch { /* Existing tabs may need one refresh after first installation. */ }
}

async function probeActive() {
  const generation = seq;
  try {
    const windows = await chrome.windows.getAll();
    const win = windows.find(w => w.focused && w.type === 'normal');
    if (!win || seq !== generation) return;
    const tabs = await chrome.tabs.query({ active: true, windowId: win.id });
    if (seq !== generation || !tabs[0]) return;
    knownTab = { id: tabs[0].id, windowId: win.id };
    await probe(tabs[0].id);
  } catch { /* A closing window is simply not a valid context. */ }
}

function trustedUI(sender) {
  return sender.id === chrome.runtime.id &&
    (sender.url === SETUP_URL || sender.url === chrome.runtime.getURL('popup.html'));
}

async function receiveFocus(message, sender) {
  const setup = sender.id === chrome.runtime.id && sender.url === SETUP_URL;
  const tabId = setup ? message.tabId : sender.tab?.id;
  if (!Number.isInteger(tabId) || (setup ? false : !sender.tab)) return;
  const frameId = setup ? 0 : (sender.frameId || 0);
  const docId = setup ? 'setup' : (sender.documentId || message.documentToken);
  if (typeof docId !== 'string' || docId.length > 200 || !Number.isInteger(message.inputId) || !Number.isSafeInteger(message.eventId)) return;
  const key = focusKey(tabId, frameId, docId, message.inputId);

  if (!message.active || message.delegated) {
    // An unrelated background frame must not cancel the focused frame.
    if (context?.tabId === tabId && context.frameId === frameId && context.documentId === docId) invalidate();
    else if (candidate?.tabId === tabId && candidate.frameId === frameId && candidate.documentId === docId) invalidate();
    return;
  }
  if (candidate?.key !== key) {
    invalidate();
    candidate = { key, tabId, frameId, documentId: docId, seq, eventId: -1 };
  }
  if (message.eventId <= candidate.eventId) return;
  candidate.eventId = message.eventId;
  const generation = seq;
  await loaded;
  if (generation !== seq) return;
  let tab, win;
  try {
    tab = await chrome.tabs.get(tabId);
    win = await chrome.windows.get(tab.windowId);
  } catch { if (generation === seq) invalidate(); return; }
  if (generation !== seq || candidate?.key !== key || candidate.eventId !== message.eventId) return;
  if (!tab.active || !win.focused || win.type !== 'normal' || tab.incognito) { invalidate(); return; }
  if (setup && tab.url !== SETUP_URL) { invalidate(); return; }
  const host = setup ? '__calibration__' : hostFromUrl(tab.url);
  if (!host) { invalidate('unsupported'); return; }
  knownTab = { id: tabId, windowId: win.id };
  if (!settings.enabled && !setup) { invalidate('paused'); return; }
  if (typeof tab.title !== 'string' || !tab.title.trim()) { invalidate('wrong_window'); return; }
  // UI focus probes deliberately carry flags only. Tab API supplies the hostname/title.
  context = {
    type: 'context', seq: generation, token: key, host, title: tab.title.slice(0, 1024),
    active: true, editable: message.editable === true, secure: message.secure === true,
    composing: message.composing === true,
    quietMs: Number.isFinite(message.quietMs) ? Math.max(0, Math.min(60000, message.quietMs)) : 0,
    desired: setup ? null : (memories[host]?.mode || null),
    calibration, strategy: settings.strategy, calibrating: setup,
    tabId, frameId, documentId: docId
  };
  // The bookkeeping fields stay in the extension; only the defined protocol leaves it.
  const { tabId: omitTab, frameId: omitFrame, documentId: omitDocument, ...payload } = context;
  post(payload);
}

function askDiagnostics(capture = false) {
  if (!connected || !port) return Promise.reject(new Error('后台程序尚未连接。请先双击安装程序，再点“重新连接”。'));
  const requestId = `diag-${++captureSerial}`;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { waitingDiagnostics.delete(requestId); reject(new Error('后台读取超时，请重新点击输入框再试。')); }, 2500);
    waitingDiagnostics.set(requestId, { resolve, reject, timer, capture });
    if (!post({ type: 'diagnostics', requestId })) {
      clearTimeout(timer); waitingDiagnostics.delete(requestId); reject(new Error('后台程序已断开。'));
    }
  });
}

async function currentHost() {
  try {
    const tabs = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    return tabs[0] && !tabs[0].incognito ? hostFromUrl(tabs[0].url) : null;
  } catch { return null; }
}

async function uiState() {
  await loaded;
  const host = await currentHost();
  const code = !settings.enabled ? 'paused' : !connected ? (lastHostError?.code || 'disconnected') :
    !calibration && !context?.calibrating ? 'need_calibration' : (nativeStatus?.code || 'waiting_focus');
  return {
    connected, connectionError, hostVersion, version: EXTENSION_VERSION,
    settings, calibrated: !!calibration, calibrationMethod: calibrationMethod(calibration),
    host, remembered: host ? memories[host]?.mode || null : null,
    code, statusText: STATUS_TEXT[code] || lastHostError?.message || nativeStatus?.message || code,
    mode: nativeStatus?.mode || null, raw: lastRaw, rawAt: lastRawAt,
    memories: { ...memories }, captures: { ...captured }
  };
}

async function handleUI(message, sender) {
  if (!trustedUI(sender)) throw new Error('不接受网页发送的设置请求。');
  await loaded;
  switch (message.type) {
    case 'ui:get': return uiState();
    case 'ui:toggle':
      settings = { ...settings, enabled: !settings.enabled };
      invalidate(settings.enabled ? 'waiting_focus' : 'paused');
      await save({ settings }); if (settings.enabled) probeActive(); return uiState();
    case 'ui:strategy':
      settings = normalizeSettings({ ...settings, strategy: message.strategy });
      invalidate(); await save({ settings }); probeActive(); return uiState();
    case 'ui:forget':
      if (!validHost(message.host)) throw new Error('网站地址无效。');
      delete memories[message.host]; invalidate(); await save({ memories: { ...memories } }); probeActive(); return uiState();
    case 'ui:clear':
      memories = Object.create(null); invalidate(); await save({ memories: {} }); probeActive(); return uiState();
    case 'ui:openSetup': await chrome.tabs.create({ url: SETUP_URL }); return { ok: true };
    case 'ui:reconnect':
      if (port) { const old = port; port = null; try { old.disconnect(); } catch {} }
      connected = false; connect(); return { ok: true };
    case 'ui:resetCaptures': captured.zh = null; captured.en = null; return { ok: true };
    case 'ui:capture': {
      if (sender.url !== SETUP_URL || !isMode(message.mode)) throw new Error('检查步骤无效。');
      if (!context?.calibrating || !context.editable || context.secure || context.composing) throw new Error('请先点击检查输入框，关闭拼音候选框，再点记录按钮。');
      const generation = seq;
      const result = await askDiagnostics(true);
      if (seq !== generation || result.seq !== generation || result.code !== 'calibrating' ||
          !Number.isFinite(result.sampleAgeMs) || result.sampleAgeMs < 0 || result.sampleAgeMs > 1500 || !rawSample(result.raw)) {
        throw new Error(`未取得有效状态（${STATUS_TEXT[result.code] || result.code || '未知'}）。请保持检查输入框焦点，松开按键后重试。`);
      }
      captured[message.mode] = rawSample(result.raw);
      lastRaw = result.raw; lastRawAt = Date.now();
      return { ok: true, sample: captured[message.mode], captures: { ...captured } };
    }
    case 'ui:commitCalibration': {
      if (sender.url !== SETUP_URL) throw new Error('请在检查页面完成此步骤。');
      const value = normalizeCalibration(captured);
      if (!value) throw new Error('两次状态无法区分。请确认第一次为“中”、第二次为“英”，然后重新记录。若仍相同，此电脑上的接口尚不兼容，程序不会自动切换。');
      calibration = value; settings = { ...settings, enabled: true };
      invalidate(); await save({ calibration, settings }); updateBadge();
      return { ok: true, method: calibrationMethod(calibration) };
    }
    case 'ui:diagnostics': {
      let result = null;
      try { result = await askDiagnostics(); } catch {}
      return {
        extensionVersion: EXTENSION_VERSION, nativeVersion: hostVersion || null,
        connected, nativeError: connectionError || null, enabled: settings.enabled,
        strategy: settings.strategy, calibrationMethod: calibrationMethod(calibration),
        calibration, savedSiteCount: Object.keys(memories).length,
        status: lastHostError?.code || result?.code || nativeStatus?.code || null,
        raw: result?.raw || lastRaw || null,
        sampleAgeMs: result?.sampleAgeMs ?? null,
        platform: 'Windows / Edge / Microsoft Pinyin',
        privacy: '不含网页地址、标题、输入文字或网站记录列表'
      };
    }
    default: throw new Error('未知设置请求。');
  }
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (!message || typeof message.type !== 'string') return false;
  if (message.type === 'page:state') {
    receiveFocus(message, sender).then(() => respond({ ok: true }), () => respond({ ok: false }));
    return true;
  }
  if (!message.type.startsWith('ui:')) return false;
  handleUI(message, sender).then(value => respond({ ok: true, value }), error => respond({ ok: false, error: error.message }));
  return true;
});

chrome.tabs.onActivated.addListener(info => {
  invalidate(); knownTab = { id: info.tabId, windowId: info.windowId }; probe(info.tabId);
});
chrome.windows.onFocusChanged.addListener(windowId => {
  invalidate(); knownTab = null;
  if (windowId !== chrome.windows.WINDOW_ID_NONE) probeActive();
});
chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (tabId !== knownTab?.id && tabId !== context?.tabId && tabId !== candidate?.tabId) return;
  if (change.url || change.status === 'loading') invalidate();
  if (change.status === 'complete' || change.title) probe(tabId);
});
chrome.tabs.onRemoved.addListener(tabId => {
  if (tabId === knownTab?.id || tabId === context?.tabId || tabId === candidate?.tabId) { invalidate(); knownTab = null; }
});
chrome.runtime.onInstalled.addListener(details => {
  loaded.then(() => {
    if (details.reason === 'install') chrome.tabs.create({ url: SETUP_URL });
  });
});
chrome.runtime.onStartup.addListener(() => loaded.then(connect));
chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === 'reconnect' && !port) loaded.then(connect); });
chrome.alarms.create('reconnect', { periodInMinutes: 1 });
loaded.then(connect).catch(error => { nativeStatus = { code: 'storage_error', message: String(error) }; updateBadge(); });
