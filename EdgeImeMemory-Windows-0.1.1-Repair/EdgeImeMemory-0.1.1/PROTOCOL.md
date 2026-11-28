# Edge IME Memory protocol (v1)

Target: Windows 10/11, Edge, Microsoft Pinyin selected, Shift toggles Chinese/English.
Extension identity: read identity.json. Native host: com.edgeimememory.host.
No network, no key/text contents, memory in chrome.storage.local. Native does not persist websites.

Native framing: 4-byte unsigned little-endian UTF-8 JSON length. Max input/output 64 KiB.
Protocol stdin EOF terminates. Single outstanding native process per extension connection.

## Extension -> native

`{type:"context",seq:1,token:"window/tab/document/focus",host:"chatgpt.com",title:"tab title",active:true,editable:true,secure:false,composing:false,quietMs:500,desired:"zh",calibration:{zh:{conversion:1025,open:1},en:{conversion:1024,open:1}},strategy:"auto"}`

- seq is a monotonically increasing context GENERATION, unchanged by heartbeats. Increase synchronously on tab/navigation/window focus changes, then immediately invalidate old context. Also increase on document input focus transitions. Ignore stale async completions.
- Heartbeat ~350ms when actual document has focus; refresh same seq/token. Native context expires after 1200ms without heartbeat. Never use incoming timestamp for expiry.
- host is top-level ASCII lowercase hostname, no URL/path/query. Skip incognito and non-HTTP(S).
- title is transient foreground HWND sanity check only, must not be persisted or logged.
- active true only if active tab in browser-focused window AND document.hasFocus. editable true only actual typing field/contenteditable, including relevant frames; secure true for password. Top frame skips heartbeat if activeElement is iframe, focused frame reports instead. Extension verifies sender active tab/window and uses TOP-LEVEL host.
- Native only reads/restores/learns with active+editable+!secure+!composing, quietMs >=150, live context, foreground msedge.exe, window title contains title, Chinese 0x0804 keyboard locale, Caps Lock off, no Ctrl/Alt/Shift/Win or mouse buttons down. Do not change other apps/ENG layout/address bar/password inputs.
- desired is zh/en or null from saved hostname memory. Once restored/learned in this generation, later desired changes MUST NOT re-enforce. Foreground restoration happens when input focus exists.
- calibration raw zh/en samples mandatory before automatic memory. If conversion native bit (bit0) differs, use that bit; else if open differs, use open. Else calibration invalid, unknown. Prefer conversion bit. Unknown never recorded as en.
- strategy auto: try native IME conversion/open setter, preserve other conversion bits, wait & verify. If verified reading disagrees after native attempt, one Shift fallback at most per generation, guarded against keys/composition/focus changing. strategy ime: no Shift fallback. strategy shift: skip setters and one guarded Shift toggle with verification.
- `calibrating:true` permits host __calibration__, valid extension UI document title, ignoring saved desired. Live raw readings for setup. Native MUST NOT restore or produce remember events in calibration context.
- `type:"suspend",seq:2` immediately invalidates current context. `type:"ping"` requests status. `type:"diagnostics"` returns status/raw without saved hostnames or titles. No arbitrary file/command requests.

## Native -> extension

`{type:"hello",version:"0.1.1",platform:"windows",pid:123}`

`{type:"status",seq:1,host:"chatgpt.com",code:"ready",message:"...",mode:"zh",raw:{conversion:1025,open:1,layout:"0804"},restored:true,calibrationValid:true}`

- Status code: waiting_focus, suspended, stale, non_edge, wrong_window, non_pinyin, caps_lock, keys_down, composing, need_calibration, unreadable, restoring, restore_failed, ready, calibrating. message can be short English; UI provides Chinese mappings.
- Do not emit status on every poll unless fields change; live raw updates should be sent when mode changes.
- `type:"remember",seq,host,mode` only after stable >=200ms readings and successful restore (if desired exists), or stable first visit. Emit on mode changes; do not re-enforce after manual Shift.
- `type:"diagnostics",version,code,raw,calibrationValid` has no website list/title/URL.
- `type:"error",code,message` on malformed protocol or host failures, no full incoming messages.

## Ownership

- Native agent owns native/*.cs and native self-tests. .NET Framework 4.x, C#5 compatible; System.Web.Extensions JavaScriptSerializer allowed. Main with --self-test runs pure engine/framing tests without Win32. WinExe works with inherited stdio; Console.OpenStandardInput/Output. Self-tests file output optionally root can adapt.
- Extension agent owns extension/* and tests/extension*.mjs. MV3 ES module worker, no external scripts/styles. Chinese UI for popup (status, site, last mode, pause, forget this site, setup/diagnostics); setup page mandatory 2-step real textbox capture with user-confirmed Chinese and English raw states. Persistent storage separated memory/settings/calibration. Do not invent records on connect or calibrate. Read identity.json key into manifest.
- Root owns installer, packaging, docs, build setup, integration fixes.

Important: root and agents must state Windows runtime is untested here. Do not claim guaranteed Windows compatibility. Calibrate failure must be visible and leave memory disabled.
