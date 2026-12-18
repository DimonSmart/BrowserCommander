# Keyboard modifiers, mouse input and clipboard

## Root-cause analysis (2026-12-18)

BrowserCommander uses a .NET MCP tool catalog, a shared execution plan, a SignalR
transport, and a Chromium Manifest V3 extension. The extension interprets
`contentScript`, `debugger`, and `tab` plan steps.

* **Modifier clicks:** `locator_click` was implemented as
  `BrowserCommandPlanBuilder.LocatorClick` -> `clickLocator` content-script
  step -> `injectedScript.js` `element.click()`. This does not act like
  a physical mouse click and has no modifier parameter. The MCP schema also
  did not expose modifiers. The SignalR transport can already carry additional
  execution-step fields.
* **Keyboard combinations:** `locator_press` focused an element and delegated
  to `pressKeyOnTab` via Chrome DevTools Protocol (CDP)
  `Input.dispatchKeyEvent`. The extension's `createKeyDefinition` accepted
  only a small list of individual keys; `Control+V` and `Control+Space`
  were rejected by that function as `unsupported_action`. It also called
  `.trim()` before checking for a literal space, making the space branch
  unreachable, and did not recognize the word `Space`.
* **Clipboard:** no dedicated clipboard MCP tools existed. A DOM read is not
  proof of a real browser copy, and browser clipboard access is subject to
  the page's origin, secure-context and user-permission rules.

There was **no evidence that the tunnel or SignalR serialization was itself
rejecting key combinations**. The execution plan simply lacked modifiers and
the browser interpreter rejected the key strings.

## Tools and examples

The optional `modifiers` field accepts **distinct**, case-sensitive values
`Control`, `Shift`, `Alt`, `Meta`. It is additive to the existing
`timeoutMs` argument.

```json
{"tool":"locator_click","arguments":{"pageId":"page:...","selector":"#item-2","modifiers":["Control","Shift"]}}
{"tool":"locator_drag_to","arguments":{"pageId":"page:...","sourceSelector":"#item-1","targetSelector":"#item-2","modifiers":["Control"]}}
{"tool":"locator_press","arguments":{"pageId":"page:...","selector":"#editor","key":"Control+V"}}
{"tool":"page_press","arguments":{"pageId":"page:...","key":"Control+Space"}}
{"tool":"clipboard_read_text","arguments":{"pageId":"page:..."}}
{"tool":"clipboard_write_text","arguments":{"pageId":"page:...","text":"example"}}
```

`locator_click` without `modifiers` intentionally retains the previous
content-script click behavior to preserve compatibility. With modifiers, the
browser performs an actual CDP `Input.dispatchMouseEvent` sequence at the
target's center. `locator_drag_to` already used CDP and now propagates the
optional modifier flags throughout mouse events.

`locator_press` accepts a single key or a combination such as
`Control+Shift+Z`, `Shift+ArrowDown`, `Control+Space`, `Shift+Tab`,
`Meta+A`, `Space`, `Escape`, `Enter`, `Delete`, `Backspace` and
`Tab`. Use `page_press` when the currently focused element should receive
the keyboard input without first focusing a locator.

Individual modifiers generate matching keydown and keyup events. Composite
operations release all dispatched modifier keys in reverse order even after
errors. Since modifiers are scoped to one atomic interaction, there is no
persistent keyboard state to clean up on page close, disconnect or failure.
For the supported selection and drag scenarios, separate
`keyboard_down`/`keyboard_up` tools are unnecessary.

## Clipboard permission and security

`clipboard_read_text` and `clipboard_write_text` use the authorized
page's real `navigator.clipboard.readText()` and `writeText()` via CDP
`Runtime.evaluate`. They neither read application DOM to fake a clipboard
result nor grant clipboard permissions. As with other browser automation
tools, the browser user must first authorize the target tab.

Clipboard API availability depends on a **secure context** (HTTPS or
trustworthy localhost origins), the browser's page permissions, and Chromium's
user-activation policy. The CDP evaluation requests `userGesture`; access
may still be denied by browser policy or origin permission. Denial yields a
`clipboard_access_denied` diagnostic with the browser's reported error.
Permissions may be granted by the browser user for that site; E2E tests
grant `clipboard-read` and `clipboard-write` to an isolated test browser
context. The extension does **not** request global clipboard permissions.

Clipboard access is to the browser's **real system clipboard**, not an
isolated sandbox clipboard. A text read can therefore expose material copied
from other applications if the page's browser permissions allow it; use
the tools only when explicitly testing clipboard operations.

## Browser and platform limitations

* This implementation uses Chromium's CDP through the `chrome.debugger`
  extension API. Firefox and non-Chromium automation backends are not
  supported by this browser path.
* Modifier clicks and drag-to operations currently target only the main
  document. Legacy unmodified locator clicks retain the old frame behavior.
* The supported key grammar is intentionally limited to named navigation/edit
  keys, `Space`, letters, digits and the four modifiers. Unknown/duplicate
  tokens return a diagnostic instead of guessing. `Control` and `Meta`
  are distinct; consumers must choose the platform-appropriate shortcut.
* Some reserved browser/OS shortcuts can be intercepted by the browser or
  operating system. CDP input cannot guarantee identical behavior for all
  shortcuts on Windows, Linux and macOS.
* `locator_drag_to` is based on low-level mouse events; applications that
  require extra drag-specific signals or cross-frame coordinates may need
  separate support.

## Regression verification

Run:

```sh
node --check BrowserCommander/wwwroot/background-agent.js
node --test scripts/background-agent.test.cjs
dotnet test BrowserCommanderServer.Tests/BrowserCommanderServer.Tests.csproj
# Build the Blazor extension and install Chromium before the E2E test:
dotnet build BrowserCommander.sln -c Debug
# Install with the generated playwright.ps1 script, then:
BROWSER_COMMANDER_RUN_E2E=1 dotnet test BrowserCommander.E2E.Tests/BrowserCommander.E2E.Tests.csproj -c Debug
```

The `keyboard-modifiers.html` fixture and `KeyboardModifierE2ETests` use
the MCP JSON tool client and a real Chromium extension/SignalR connection.
The unit tests also exercise CDP event flags, error recovery and permission
diagnostics. CI runs these suites on pushes to `main`.

## Upgrade and restart

Updating only the MCP server is **insufficient**, because the browser
service worker executes the input events. Rebuild and restart the local
BrowserCommander server (and any stdio bridge), reinstall/reload the
unpacked extension from the newly built bundle in `chrome://extensions`,
and refresh the authorized pages. Re-authorize tabs if the extension
installation has changed identity. Existing MCP tool names and original
parameters remain supported.
