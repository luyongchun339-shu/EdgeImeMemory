import { modeName } from './core.mjs';
const $ = id => document.getElementById(id);
const documentToken = crypto.randomUUID();
let tabId = null, inputId = 0, eventId = 0, previousElement = null, composing = false, lastInputAt = 0;
let current = null, memorySignature = '', lastActive = null;

async function call(type, args = {}) {
  const result = await chrome.runtime.sendMessage({ type, ...args });
  if (!result?.ok) throw new Error(result?.error || '扩展没有响应，请刷新检查页面。');
  return result.value;
}
function showError(error) { $('globalError').textContent = error.message; $('globalError').classList.remove('hidden'); }
function message(text, ok = false) {
  $('captureMessage').textContent = text;
  $('captureMessage').className = `notice ${ok ? 'success' : 'error'} tiny`;
}
function describe(sample) { return sample ? `转换码 ${sample.conversion} · 开关 ${sample.open}` : '尚未记录'; }

function sendFocus(periodic = false) {
  if (tabId === null) return;
  const el = document.activeElement;
  if (previousElement !== el) { inputId++; previousElement = el; }
  const active = document.hasFocus() && document.visibilityState === 'visible';
  if (periodic && !active && lastActive === false) return;
  lastActive = active;
  chrome.runtime.sendMessage({
    type: 'page:state', tabId, documentToken, inputId, eventId: ++eventId,
    active, editable: el === $('testInput'), secure: false, composing,
    quietMs: Math.min(60000, Math.max(0, Date.now() - lastInputAt))
  }).catch(() => {});
}
chrome.tabs.getCurrent().then(tab => { tabId = tab?.id ?? null; sendFocus(); });
for (const name of ['focusin', 'focusout', 'visibilitychange']) document.addEventListener(name, () => sendFocus(), true);
for (const name of ['focus', 'blur', 'pageshow', 'pagehide']) window.addEventListener(name, () => sendFocus(), true);
for (const name of ['keydown', 'keyup', 'input', 'beforeinput']) {
  $('testInput').addEventListener(name, () => { lastInputAt = Date.now(); sendFocus(); }, true);
}
$('testInput').addEventListener('compositionstart', () => { composing = true; lastInputAt = Date.now(); sendFocus(); });
$('testInput').addEventListener('compositionend', () => { composing = false; lastInputAt = Date.now(); sendFocus(); });
setInterval(() => sendFocus(true), 350);

function renderMemories(force = false) {
  if (!current) return;
  const filter = $('filter').value.trim().toLowerCase();
  const entries = Object.entries(current.memories).sort((a, b) => b[1].updatedAt - a[1].updatedAt);
  const signature = JSON.stringify([filter, entries]);
  if (!force && memorySignature === signature) return;
  memorySignature = signature;
  $('memoryCount').textContent = String(entries.length);
  $('clearMemories').disabled = !entries.length;
  const list = $('memoryList'); list.replaceChildren();
  const shown = entries.filter(([host]) => host.includes(filter));
  if (!shown.length) {
    const empty = document.createElement('p'); empty.className = 'empty';
    empty.textContent = entries.length ? '没有匹配的网站。' : '尚无记录。完成检查后，在普通网站的输入框中选择中英文，等待约一秒即可。';
    list.append(empty); return;
  }
  for (const [host, record] of shown) {
    const row = document.createElement('div'); row.className = 'memory-item';
    const name = document.createElement('span'); name.className = 'host'; name.textContent = host;
    const mode = document.createElement('span'); mode.className = 'pill'; mode.textContent = modeName(record.mode);
    const remove = document.createElement('button'); remove.className = 'small'; remove.textContent = '忘记'; remove.setAttribute('aria-label', `忘记 ${host}`);
    remove.addEventListener('click', async () => { try { await call('ui:forget', { host }); await refresh(); } catch (e) { showError(e); } });
    row.append(name, mode, remove); list.append(row);
  }
}

async function refresh() {
  try {
    current = await call('ui:get');
    $('connection').textContent = current.connected ? '后台已连接' : '后台未连接';
    $('connection').className = `pill ${current.connected ? 'good' : 'warn'}`;
    $('connectHelp').classList.toggle('hidden', current.connected);
    $('calibrationPill').textContent = current.calibrated ? '识别已确认' : '尚未检查';
    $('calibrationPill').className = `pill ${current.calibrated ? 'good' : 'warn'}`;
    $('captureZh').disabled = !current.connected;
    $('captureEn').disabled = !current.connected;
    $('saveCalibration').disabled = !current.captures.zh || !current.captures.en;
    $('sampleZh').textContent = describe(current.captures.zh);
    $('sampleEn').textContent = describe(current.captures.en);
    $('liveStatus').textContent = current.statusText;
    $('raw').textContent = current.raw ? describe(current.raw) : '等待读取';
    $('enabledLabel').textContent = current.settings.enabled ? '自动记忆已开启' : '自动记忆已暂停';
    $('toggle').textContent = current.settings.enabled ? '暂停记忆' : '继续记忆';
    if (document.activeElement !== $('strategy')) $('strategy').value = current.settings.strategy;
    $('version').textContent = current.version;
    renderMemories();
  } catch (error) { showError(error); }
}

for (const [id, mode] of [['captureZh', 'zh'], ['captureEn', 'en']]) {
  // Keep the real textarea focused. Capture happens on click after mouse release,
  // so the native mouse-button guard is clear when the diagnostic sample is taken.
  $(id).addEventListener('mousedown', event => event.preventDefault());
  $(id).addEventListener('pointerdown', event => event.preventDefault());
  $(id).addEventListener('click', async () => {
    try {
      if (document.activeElement !== $('testInput')) throw new Error('请先点击检查输入框，再按 Shift 选好状态，然后点击记录按钮。');
      const result = await call('ui:capture', { mode });
      message(`已记录${modeName(mode)}：${describe(result.sample)}。`, true);
      await refresh();
    } catch (error) { message(error.message); }
  });
}
$('saveCalibration').addEventListener('click', async () => {
  try {
    await call('ui:commitCalibration');
    message('识别检查已保存。请刷新普通网页，然后在两个网站的输入框中分别选择中英文，测试恢复。', true);
    await refresh();
  } catch (error) { message(error.message); }
});
$('resetCaptures').addEventListener('click', async () => {
  try { await call('ui:resetCaptures'); $('captureMessage').textContent = ''; $('captureMessage').className = 'message-space tiny'; await refresh(); $('testInput').focus(); } catch (e) { showError(e); }
});
$('reconnect').addEventListener('click', async () => { try { await call('ui:reconnect'); await refresh(); } catch (e) { showError(e); } });
$('toggle').addEventListener('click', async () => { try { await call('ui:toggle'); await refresh(); } catch (e) { showError(e); } });
$('strategy').addEventListener('change', async () => { try { await call('ui:strategy', { strategy: $('strategy').value }); await refresh(); } catch (e) { showError(e); } });
$('filter').addEventListener('input', () => renderMemories(true));
$('clearMemories').addEventListener('click', async () => {
  if (!confirm('清空本机保存的所有网站中英文记录？识别检查和设置会保留。')) return;
  try { await call('ui:clear'); await refresh(); } catch (e) { showError(e); }
});
$('copyDiagnostics').addEventListener('click', async () => {
  try {
    const report = await call('ui:diagnostics');
    const text = JSON.stringify(report, null, 2);
    $('diagnosticText').textContent = text;
    try { await navigator.clipboard.writeText(text); $('copyMessage').textContent = '已复制。可以粘贴到聊天中。'; }
    catch { $('diagnosticText').parentElement.open = true; $('copyMessage').textContent = '自动复制未成功。请从下方诊断文本中手动选择并复制。'; }
  } catch (e) { $('copyMessage').textContent = e.message; }
});
refresh();
setInterval(refresh, 700);
