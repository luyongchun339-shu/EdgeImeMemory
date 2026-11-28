import { modeName } from './core.mjs';
const $ = id => document.getElementById(id);
let current = null;
async function call(type, args = {}) {
  const result = await chrome.runtime.sendMessage({ type, ...args });
  if (!result?.ok) throw new Error(result?.error || '扩展暂时未响应，请重新打开弹窗。');
  return result.value;
}
function showError(error) { $('error').textContent = error.message; $('error').classList.remove('hidden'); }
async function render() {
  try {
    current = await call('ui:get');
    $('host').textContent = current.host || '当前页面不参与记忆';
    $('mode').textContent = modeName(current.remembered);
    $('mode').style.fontSize = current.remembered ? '25px' : '14px';
    $('status').textContent = current.statusText;
    $('dot').classList.toggle('online', current.connected && current.calibrated && current.settings.enabled);
    $('toggle').textContent = current.settings.enabled ? '暂停记忆' : '继续记忆';
    $('forget').disabled = !current.host || !current.remembered;
    $('reconnect').classList.toggle('hidden', current.connected);
    $('setup').textContent = current.calibrated ? '检查与设置' : '完成首次识别检查';
  } catch (e) { showError(e); }
}
$('toggle').addEventListener('click', async () => { try { await call('ui:toggle'); await render(); } catch (e) { showError(e); } });
$('forget').addEventListener('click', async () => { try { await call('ui:forget', { host: current.host }); await render(); } catch (e) { showError(e); } });
$('setup').addEventListener('click', async () => { try { await call('ui:openSetup'); window.close(); } catch (e) { showError(e); } });
$('reconnect').addEventListener('click', async () => { try { await call('ui:reconnect'); await render(); } catch (e) { showError(e); } });
render();
setInterval(render, 700);
