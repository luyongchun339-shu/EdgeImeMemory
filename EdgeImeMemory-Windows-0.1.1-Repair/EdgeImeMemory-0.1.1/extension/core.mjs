/** Pure policy helpers. Never receive or inspect typed webpage text. */
export function hostFromUrl(value) {
  try {
    const url = new URL(value);
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
    const host = url.hostname.toLowerCase().replace(/\.$/, '');
    return host.length > 0 && host.length <= 253 && !host.startsWith('.') &&
      /^[a-z0-9.\-:\[\]]+$/.test(host) ? host : null;
  } catch { return null; }
}

export function validHost(value) {
  return typeof value === 'string' && value.length > 0 && value.length <= 253 &&
    !/[\s/@?#\\]/.test(value) && hostFromUrl(`https://${value}`) === value;
}

export function isMode(value) { return value === 'zh' || value === 'en'; }
export function modeName(value) { return value === 'zh' ? '中文' : value === 'en' ? '英文' : '尚未记忆'; }

export function normalizeSettings(value) {
  return {
    enabled: value?.enabled !== false,
    strategy: ['auto', 'ime', 'shift'].includes(value?.strategy) ? value.strategy : 'auto'
  };
}

export function rawSample(value) {
  if (!value || !Number.isSafeInteger(value.conversion) || value.conversion < 0 ||
      value.conversion > 0xffff || !Number.isInteger(value.open) || ![0, 1].includes(value.open)) return null;
  if (value.layout && !/^0x?0?804$/i.test(String(value.layout)) && String(value.layout).toLowerCase() !== '0804') return null;
  return { conversion: value.conversion, open: value.open };
}

export function calibrationMethod(value) {
  const zh = rawSample(value?.zh), en = rawSample(value?.en);
  if (!zh || !en) return null;
  if ((zh.conversion & 1) !== (en.conversion & 1)) return 'conversion';
  if (zh.open !== en.open) return 'open';
  return null;
}

export function normalizeCalibration(value) {
  return calibrationMethod(value) ? { zh: rawSample(value.zh), en: rawSample(value.en) } : null;
}

export function normalizeMemories(value) {
  const out = Object.create(null);
  if (!value || typeof value !== 'object' || Array.isArray(value)) return out;
  for (const [host, record] of Object.entries(value).slice(0, 5000)) {
    if (validHost(host) && isMode(record?.mode)) {
      out[host] = { mode: record.mode, updatedAt: Number.isSafeInteger(record.updatedAt) ? record.updatedAt : 0 };
    }
  }
  return out;
}

export function canRemember(context, message, enabled, calibration) {
  return !!(enabled && calibrationMethod(calibration) && context &&
    !context.calibrating && context.active && context.editable && !context.secure &&
    !context.composing && context.seq === message.seq && context.host === message.host &&
    validHost(message.host) && isMode(message.mode));
}

export function focusKey(tabId, frameId, documentId, inputId) {
  return `${tabId}:${frameId}:${documentId}:${inputId}`;
}

export const STATUS_TEXT = Object.freeze({
  waiting_focus: '等待网页输入框获得焦点', suspended: '已暂停当前页面', stale: '页面已失焦，等待重新点击输入框',
  non_edge: '当前前台不是 Edge', wrong_window: '等待当前 Edge 窗口确认',
  non_pinyin: '请先选择中文（简体）微软拼音', caps_lock: '请关闭 Caps Lock', keys_down: '等待按键释放',
  composing: '正在输入拼音，暂不切换', need_calibration: '请先完成中英文识别检查',
  unreadable: '未能读取输入法状态，请打开检查页面', restoring: '正在恢复上次状态',
  restore_failed: '未能恢复，已保留原记录，请查看诊断', ready: '正在记忆当前网站',
  calibrating: '正在读取检查输入框的状态', disconnected: '后台程序未连接', paused: '自动记忆已暂停',
  connecting: '正在连接 Windows 后台程序', unsupported: '此页面不支持自动记忆',
  already_running: '后台已被另一个 Edge 个人资料占用，请只在一个个人资料启用本扩展',
  startup_failed: 'Windows 后台程序启动失败，请重新运行安装程序',
  unauthorized_origin: '扩展身份不匹配，请重新安装配套程序',
  storage_error: '本机保存失败，请检查 Edge 的可用存储空间'
});
