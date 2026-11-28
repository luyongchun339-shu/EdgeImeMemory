(() => {
  if (globalThis.__edgeImeMemoryLoaded) return;
  globalThis.__edgeImeMemoryLoaded = true;
  const documentToken = crypto.randomUUID();
  let inputId = 0, eventId = 0, lastElement = null, composing = false, lastInputAt = 0, stopped = false;
  let lastActive = null, lastSentAt = 0;

  function focusedElement() {
    let el = document.activeElement;
    while (el?.shadowRoot?.activeElement) el = el.shadowRoot.activeElement;
    return el;
  }
  function snapshot() {
    const el = focusedElement();
    if (el !== lastElement) { inputId++; lastElement = el; }
    const tag = el?.tagName?.toLowerCase() || '';
    const type = tag === 'input' ? String(el.type).toLowerCase() : '';
    const secure = type === 'password';
    const editable = tag === 'textarea' || (tag === 'input' && ['text', 'search', 'url', 'tel', 'email', 'password'].includes(type)) || !!el?.isContentEditable;
    return {
      type: 'page:state', documentToken, inputId, eventId: ++eventId,
      active: document.hasFocus() && document.visibilityState === 'visible',
      delegated: tag === 'iframe' || tag === 'frame',
      editable: editable && !el?.disabled && !el?.readOnly,
      secure, composing,
      quietMs: Math.min(60000, Math.max(0, Date.now() - lastInputAt))
    };
  }
  function send(periodic = false) {
    if (stopped) return;
    try {
      const data = snapshot();
      if (!data.active && periodic && lastActive === false) return;
      lastActive = data.active; lastSentAt = Date.now();
      const promise = chrome.runtime.sendMessage(data);
      if (promise?.catch) promise.catch(() => { stopped = true; });
    } catch { stopped = true; }
  }
  // Only timing and focus flags are sent. No key value, typed text or DOM contents are read.
  for (const name of ['keydown', 'keyup', 'beforeinput', 'input']) {
    document.addEventListener(name, () => { lastInputAt = Date.now(); if (Date.now() - lastSentAt >= 60) send(); }, true);
  }
  document.addEventListener('compositionstart', () => { composing = true; lastInputAt = Date.now(); send(); }, true);
  document.addEventListener('compositionend', () => { composing = false; lastInputAt = Date.now(); send(); }, true);
  for (const name of ['focusin', 'focusout', 'visibilitychange']) document.addEventListener(name, () => send(), true);
  for (const name of ['focus', 'blur', 'pageshow', 'pagehide']) window.addEventListener(name, () => send(), true);
  chrome.runtime.onMessage.addListener(message => { if (message?.type === 'ime:probe') send(); });
  setInterval(() => send(true), 350);
  send();
})();
