# Edge IME Memory 0.1.1

## Scope

This is a complete first implementation for one Edge profile on Windows 10/11,
using Microsoft Pinyin's Chinese/English mode toggled with Shift. The supplied
Windows EXEs are already compiled. No Python, AutoHotkey, Node or SDK is needed
to use the application. Windows' installed .NET Framework 4.x is required.

The first release restores when a web input/editor gains focus, after a short
quiet period. It does not promise a taskbar change immediately upon opening a
tab with no editable focus. An initial two-mode calibration must succeed.
Windows/Edge/Pinyin integration has **not** been exercised on real Windows in
this development environment. Pure program tests and simulated extension tests
do not establish that Windows IME calls work on every machine.

## Data flow

1. The MV3 extension obtains the active tab's URL via the tabs API and extracts
   its hostname. All paths and query strings are discarded before IPC/storage.
2. Content scripts send focus, editable/password, composition, and recent input
   timing flags. They never read input values, key identities or document text.
3. The service worker validates the tab/window/document, increments a generation
   on context changes and sends a Native Messaging context.
4. The Windows helper independently checks foreground Edge process, actual GUI
   focus HWND, transient page-title match, Chinese keyboard locale, Caps Lock,
   modifier/mouse state, heartbeat freshness and composition/focus flags.
5. The helper reads the foreground thread's default IME window using bounded
   `SendMessageTimeoutW` requests. It classifies raw conversion/open state only
   using a calibration confirmed by the user.
6. On a remembered host, it restores then verifies the state. On a first visit,
   it learns the initial stable state. After restoration it observes subsequent
   changes, including a manual Shift, without repeatedly enforcing the old mode.
7. A generation-tagged remember event is accepted only for the current context.
   The extension writes the host/mode record to `chrome.storage.local`.

Native Messaging is a browser-managed stdin/stdout pipe. There is no listening
HTTP port, localhost server, download service, telemetry or network request.
The Windows process exits when the native pipe closes. No Windows service or
startup task is installed. Edge background-app settings may keep the browser
and its extension connection alive after its last visible window closes; with
no active input context the helper does not alter the input method.

## What is stored

- Full lowercase hostname -> `zh`/`en`, with last-update time.
- User settings and two calibration samples.
- At most 5,000 host records; oldest entries are pruned when the limit is reached.

Raw URLs, paths, query strings, page titles, page text, input contents and key
values are not stored. The current tab title is used transiently for a foreground
window sanity check, not as the key for the memory. Diagnostic output omits the
saved website list and page titles. Calibration reads the input method state,
not text typed into the test textarea.

## Focus and race handling

- A synchronous suspend invalidates the old generation before asynchronous tab
  or window queries complete. Old query completions and native replies are ignored.
- Active focus heartbeats arrive approximately every 350 ms. A native context
  expires after 1,200 ms. Hidden/unfocused frames do not keep sending heartbeats.
- Heartbeats for the same focus do not restart the restore operation.
- The currently focused frame supplies input flags, while the top-level tab
  supplies the website hostname. HTTP(S) iframes are supported when accessible
  to the extension; opaque/sandboxed or browser-owned frames may not be.
- Real input activity is allowed to finish before an action. Restoration is
  bounded. A failure preserves established memory and is visible in the UI.
- A restore can use direct IME commands followed by a single guarded Shift
  fallback, or the user can select the direct-only / Shift strategies.
- Direct conversion changes preserve the non-language conversion bits.
- No operation changes the selected system keyboard layout. When ENG is
  selected instead of Microsoft Pinyin, the tool pauses.

There is still a small unavoidable delay between browser DOM events and the
native focus state. The independent HWND/process/title checks reduce stale
actions but do not constitute OS-level atomicity. This first release is intended
for one Edge profile with ordinary full-tab pages. Edge split-screen/sidebar
editors and unusual embedded editors may require further compatibility work.

## Calibration and honest failure

Windows may return a successful legacy IME message with a constant zero value
in an unsupported context. Therefore zero is not blindly interpreted as English.
The user records a known Chinese state and a known English state. Different
native conversion bit 0 values are preferred. If only open-state values differ,
the verified open-state mapping is used. Equal/non-distinguishable readings are
rejected and automatic memory remains disabled until a valid check is saved.

Calibration validates reading on the setup page. It does not certify every web
control or the write path; each restoration still requires readback. A Windows
or input-method change may require repeating the check.

The helper checks Chinese locale 0x0804 and relies on the user's selection of
Microsoft Pinyin. It does not claim to uniquely identify every third-party IME
that shares that locale. Do not reuse a Pinyin calibration for another IME.

## Installation

`Install.exe` is a normal per-user Windows Forms application. It copies the
extension/native helper to `%LOCALAPPDATA%\EdgeImeMemory`, verifies the stable
extension ID, runs native pure self-tests and registers the native host only
after successful preparation.

The registry path is:

`HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.edgeimememory.host`

Both Windows registry views are handled. The manifest allows only the packaged
extension ID. The helper independently validates the launching extension origin.
The extension includes a public `manifest.key` to keep the unpacked ID stable;
no private signing key is shipped or needed for unpacked use.

The user must manually load the extension through Edge's Developer mode.
The installer does not bypass browser policy or force-install an extension.
For this repair, disable the extension before installing and then re-enable and reload it. The existing extension ID and installation path are retained. Initial releases do not provide an
automatic updater.

Uninstallation does not edit Edge's profile database. Remove the extension in
Edge to delete its storage, then run `Uninstall.exe` for native registration/files.

## Build and tests

Source is in `native/*.cs`, `tools/Installer.cs` and `extension/`.
The root `Repair-and-Install.cmd` builds all executables on the target Windows computer with its .NET Framework C# compiler. No prebuilt executables are included in this repair package.

Automated results are documented in `TESTING.md` and reports in `tests/`.
The native `--self-test` entrypoint exercises pure framing/calibration/restore
logic without executing Win32 functions. It is not a Windows compatibility test.

## Primary references

- Microsoft Edge Native Messaging: https://learn.microsoft.com/en-us/microsoft-edge/extensions/developer-guide/native-messaging
- Chromium extension service worker lifecycle: https://developer.chrome.com/docs/extensions/develop/concepts/service-workers/lifecycle
- Tabs API: https://developer.chrome.com/docs/extensions/reference/api/tabs
- Windows API: https://developer.chrome.com/docs/extensions/reference/api/windows
- GetGUIThreadInfo: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getguithreadinfo
- ImmGetDefaultIMEWnd: https://learn.microsoft.com/en-us/windows/win32/api/imm/nf-imm-immgetdefaultimewnd
- IME conversion flags: https://learn.microsoft.com/en-us/windows/win32/intl/ime-conversion-mode-values
- SendMessageTimeoutW: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendmessagetimeoutw
- SendInput: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput
- Microsoft Pinyin mode usage: https://learn.microsoft.com/en-us/globalization/input/simplified-chinese-ime
- TSF compartment scopes: https://learn.microsoft.com/en-us/windows/win32/tsf/predefined-compartments

The implementation is original. These references describe platform behavior;
they do not certify the package's behavior on an individual Windows installation.
