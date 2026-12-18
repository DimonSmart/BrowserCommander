const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const crypto = require('node:crypto');

const source = fs.readFileSync('BrowserCommander/wwwroot/background-agent.js', 'utf8');
const sessionKey = 'browserCommander.authorizationState';
const rs = '\x1e';
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
async function waitFor(check, timeout = 3000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    if (await check()) return;
    await sleep(15);
  }
  assert.fail('Timed out waiting for background agent condition.');
}

function createHarness({ count = 3, online = false, sessionStorage = {}, beforeRegistrationAck, acceptCommand = true, debuggerCommand } = {}) {
  const tabs = Array.from({ length: count }, (_, i) => ({
    id: i + 1, windowId: 1, active: i === 0,
    title: 'Tab ' + (i + 1), url: 'https://example.com/' + (i + 1)
  }));
  const listeners = {};
  const saved = { ...sessionStorage };
  const local = {
    'browserCommander.serverAddress': 'http://localhost:5082',
    'browserCommander.commandTimeoutMs': 30000
  };
  const invocations = [];
  const sockets = [];
  let connected = online;
  let failStorageSet = false;

  function event(name) {
    return { addListener(handler) { listeners[name] = handler; } };
  }
  function emit(socket, data) {
    for (const listener of socket.listeners.message ?? [])
      listener({ data: JSON.stringify(data) + rs });
  }
  class MockSocket {
    static OPEN = 1;
    constructor(url) {
      this.readyState = 0;
      this.listeners = {};
      sockets.push(this);
      queueMicrotask(() => {
        this.readyState = 1;
        this.fire('open', {});
        emit(this, {});
      });
    }
    addEventListener(name, listener) {
      (this.listeners[name] ??= []).push(listener);
    }
    fire(name, data) {
      for (const fn of this.listeners[name] ?? []) fn(data);
    }
    send(raw) {
      const request = JSON.parse(raw.split(rs)[0]);
      if (!request.target) return;
      invocations.push(request);
      if (request.invocationId) {
        const revision = request.arguments?.[0]?.stateRevision ?? 0;
        queueMicrotask(() => {
          if (request.target === 'RegisterAgent' && beforeRegistrationAck)
            beforeRegistrationAck(request, command => emit(this, { type: 1, target: 'ExecuteCommand', arguments: [command] }));
          emit(this, {
            type: 3, invocationId: request.invocationId,
            result: request.target === 'CompleteCommand' ? null
              : request.target === 'AcceptCommand' ? acceptCommand
              : { accepted: true, stateRevision: revision, serverInstanceId: 'server-1' }
          });
        });
      }
    }
    close() {
      this.readyState = 3;
      this.fire('close', { code: 1000 });
    }
  }

  const chrome = {
    runtime: {
      id: 'extension-1', getURL: value => 'chrome-extension://extension-1/' + value,
      onMessage: event('message'), onInstalled: event('installed'), onStartup: event('startup')
    },
    tabs: {
      onActivated: event('activated'), onCreated: event('created'),
      onRemoved: event('removed'), onUpdated: event('updated'),
      query: async () => tabs.slice(),
      get: async id => {
        const tab = tabs.find(t => t.id === id);
        if (!tab) throw Error('No tab');
        return tab;
      },
      create: async () => ({}),
      update: async () => ({})
    },
    scripting: {
      executeScript: async () => [{ result: { exists: true, visible: true, x: 45, y: 55 } }]
    },
    storage: {
      session: {
        get: async key => ({ [key]: saved[key] }),
        set: async values => {
          if (failStorageSet) throw Error('Simulated storage failure');
          Object.assign(saved, structuredClone(values));
        }
      },
      local: {
        get: async key => ({ [key]: local[key] }),
        set: async values => Object.assign(local, values)
      }
    },
    action: {
      setBadgeText: async () => {}, setBadgeBackgroundColor: async () => {},
      setTitle: async () => {}
    },
    debugger: {
      onEvent: event('debugEvent'), onDetach: event('debugDetach'),
      getTargets: async () => [], attach: async () => {},
      sendCommand: async (target, method, params) => debuggerCommand ? debuggerCommand(target, method, params, listeners) : ({}), detach: async () => {}
    },
    alarms: { onAlarm: event('alarm'), create: () => {}, clear: async () => {} }
  };
  const context = {
    chrome, WebSocket: MockSocket, navigator: { userAgent: 'Chrome/125' },
    crypto: crypto.webcrypto, console: { ...console, warn: () => {} },
    URL, fetch: async url => {
      if (!connected) throw Error('Offline');
      if (String(url).includes('/negotiate')) {
        return { ok: true, json: async () => ({ connectionToken: 'token' }) };
      }
      return { ok: true, json: async () => [] };
    },
    setTimeout: (fn, ms) => {
      const timer = setTimeout(fn, ms);
      if (ms > 1000) timer.unref();
      return timer;
    },
    clearTimeout, setInterval: () => 0, clearInterval: () => {},
    structuredClone, Date, JSON, Promise
  };
  vm.runInNewContext(source, context, { filename: 'background-agent.js' });
  return {
    saved, tabs, invocations, sockets, listeners,
    execute(command) { return context.executeCommand(command); },
    setOnline(value) { connected = value; },
    failStorage(value) { failStorageSet = value; },
    async message(type, tabId, additional = {}) {
      return new Promise(resolve => listeners.message({ type, tabId, ...additional }, {}, resolve));
    },
    async status() { return this.message('status'); }
  };
}

test('offline authorization is committed in session storage and survives worker restart', async () => {
  const h = createHarness({ online: false, count: 2 });
  await waitFor(async () => Boolean(h.saved[sessionKey]));
  const response = await h.message('authorizeTab', 1);
  assert.equal(response.ok, true);
  assert.equal(response.connected, false);
  assert.equal(response.syncStatus, 'Pending');
  assert.deepEqual(h.saved[sessionKey].authorizedTabs.map(t => t.tabId), [1]);

  const restarted = createHarness({ online: false, count: 2, sessionStorage: h.saved });
  await waitFor(async () => (await restarted.status()).allowedTabs.length === 1);
  assert.equal((await restarted.status()).agentId, response.agentId);
});

test('parallel authorizations cannot exceed 64 grants per profile', async () => {
  const h = createHarness({ online: false, count: 66 });
  await waitFor(async () => Boolean(h.saved[sessionKey]));
  const results = await Promise.all(h.tabs.map(t => h.message('authorizeTab', t.id)));
  assert.equal(results.filter(r => r.ok).length, 64);
  assert.equal(h.saved[sessionKey].authorizedTabs.length, 64);
  assert.equal(results.filter(r => r.errorCode === 'authorization_limit_reached').length, 2);
  assert.equal((await h.message('authorizeTab', 1)).ok, true);
  assert.equal(h.saved[sessionKey].authorizedTabs.length, 64);
  assert.equal((await h.message('revokeTab', 1)).ok, true);
  assert.equal((await h.message('authorizeTab', 65)).ok, true);
});

test('failed storage write never authorizes and server ACK is required for Synced', async () => {
  const h = createHarness({ online: true, count: 2 });
  await waitFor(async () => (await h.status()).syncStatus === 'Synced');
  h.failStorage(true);
  const failed = await h.message('authorizeTab', 1);
  assert.equal(failed.ok, false);
  assert.equal(h.saved[sessionKey].authorizedTabs.length, 0);
  h.failStorage(false);
  const authorized = await h.message('authorizeTab', 1);
  assert.equal(authorized.ok, true);
  await waitFor(async () => (await h.status()).syncStatus === 'Synced'
    && (await h.status()).lastAcknowledgedRevision >= 1);
  assert.equal(h.invocations.some(i => i.target === 'RegisterAgent' && i.invocationId), true);
  assert.equal(h.invocations.some(i => i.target === 'UpdateTabs' && i.invocationId), true);
});

test('closing a tab removes only its grant and tab ID reuse cannot restore it', async () => {
  const h = createHarness({ online: false, count: 2 });
  await waitFor(async () => Boolean(h.saved[sessionKey]));
  await h.message('authorizeTab', 1);
  h.tabs.shift();
  h.listeners.removed(1);
  await waitFor(async () => h.saved[sessionKey].authorizedTabs.length === 0);
  h.tabs.push({ id: 1, windowId: 2, active: false, title: 'Replacement', url: 'https://new.test' });
  assert.equal((await h.status()).allowedTabs.length, 0);
});

test('late close and message from an obsolete socket cannot reset a new connection', async () => {
  const h = createHarness({ online: true, count: 1 });
  await waitFor(async () => (await h.status()).syncStatus === 'Synced');
  const first = h.sockets[0];
  const switched = await h.message('saveExtensionSettings', null, {
    serverAddress: 'http://localhost:5091', commandTimeoutMs: 30000
  });
  assert.equal(switched.ok, true);
  await waitFor(async () => h.sockets.length >= 2
    && (await h.status()).syncStatus === 'Synced');
  first.fire('close', { code: 1006 });
  for (const listener of first.listeners.message ?? [])
    listener({ data: JSON.stringify({ type: 7 }) + rs });
  const status = await h.status();
  assert.equal(status.connected, true);
  assert.equal(status.syncStatus, 'Synced');
});

test('command dispatched before registration ACK is acknowledged and executed', async () => {
  const offline = createHarness({ count: 1 });
  await waitFor(async () => Boolean(offline.saved[sessionKey]));
  await offline.message('authorizeTab', 1);
  const h = createHarness({ online: true, count: 1, sessionStorage: offline.saved,
    beforeRegistrationAck: (request, dispatch) => dispatch({
      commandId: 'early', agentId: request.arguments[0].agentId, tabId: 1,
      action: 'pageTitle', requiresReceipt: true
    })
  });
  await waitFor(() => h.invocations.some(i => i.target === 'CompleteCommand'));
  const result = h.invocations.find(i => i.target === 'CompleteCommand').arguments[0];
  assert.equal(result.commandId, 'early');
  assert.equal(result.success, true);
  assert.equal(result.title, 'Tab 1');
  assert.equal(h.invocations.filter(i => i.target === 'AcceptCommand').length, 1);
  assert.equal(h.invocations.filter(i => i.target === 'ReportCommandFinished').length, 1);
});

test('server rejecting receipt prevents execution and completion', async () => {
  const offline = createHarness({ count: 1 });
  await waitFor(async () => Boolean(offline.saved[sessionKey]));
  await offline.message('authorizeTab', 1);
  const h = createHarness({ online: true, count: 1, sessionStorage: offline.saved, acceptCommand: false,
    beforeRegistrationAck: (request, dispatch) => dispatch({
      commandId: 'expired', agentId: request.arguments[0].agentId, tabId: 1,
      action: 'pageTitle', requiresReceipt: true
    })
  });
  await waitFor(() => h.invocations.some(i => i.target === 'AcceptCommand'));
  await waitFor(async () => (await h.status()).syncStatus === 'Synced');
  assert.equal(h.invocations.some(i => i.target === 'CompleteCommand' || i.target === 'ReportCommandFinished'), false);
});

test('native confirm interrupts evaluation; only its exact ID can be handled, then operations resume', async () => {
  let finishEvaluation;
  let handled = 0;
  const h = createHarness({ count: 2, debuggerCommand: async (target, method, params, listeners) => {
    if (method === 'Runtime.evaluate') {
      listeners.debugEvent(target, 'Page.javascriptDialogOpening', {
        type: 'confirm', message: 'Delete?', url: 'https://example.com/1'
      });
      return new Promise(resolve => { finishEvaluation = resolve; });
    }
    if (method === 'Page.handleJavaScriptDialog') {
      handled++;
      assert.equal(params.accept, false);
      listeners.debugEvent(target, 'Page.javascriptDialogClosed', { result: false });
      finishEvaluation({ result: { value: false } });
    }
    return {};
  } });
  await h.message('authorizeTab', 1);
  const command = (operation, extra = {}, tabId = 1) => ({
    commandId: crypto.randomUUID(), tabId, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation, ...extra }] }
  });
  const result = await h.execute(command('evaluate', { script: 'confirm("Delete?")' }));
  assert.equal(result.errorCode, 'dialog_opened');
  assert.equal(result.dialog.message, 'Delete?');
  const dialogId = result.dialog.dialogId;
  const read = await h.execute(command('getDialog'));
  assert.equal(read.success, true);
  assert.equal(read.dialog.dialogId, dialogId);
  assert.equal((await h.execute(command('handleDialog', { dialogId: 'stale', accept: false }))).errorCode, 'dialog_changed');
  assert.equal((await h.execute(command('handleDialog', { dialogId, accept: true }, 2))).errorCode, 'tab_not_authorized');
  assert.equal(handled, 0);
  assert.equal((await h.execute(command('handleDialog', { dialogId, accept: false }))).success, true);
  assert.equal(handled, 1);
  assert.equal((await h.execute(command('getDialog'))).exists, false);
  assert.equal((await h.execute(command('handleDialog', { dialogId, accept: false }))).errorCode, 'dialog_not_found');
  await h.message('revokeTab', 1);
  assert.equal((await h.execute(command('getDialog'))).errorCode, 'tab_not_authorized');
});

test('prompt input is explicit and user-driven closing clears the tracked dialog', async () => {
  const calls = [];
  const h = createHarness({ count: 1, debuggerCommand: async (target, method, params, listeners) => {
    if (method === 'Page.handleJavaScriptDialog') {
      calls.push(params);
      listeners.debugEvent(target, 'Page.javascriptDialogClosed', { result: true });
    }
    return {};
  } });
  assert.equal((await h.message('authorizeTab', 1)).ok, true);
  const command = (operation, extra = {}) => ({
    commandId: crypto.randomUUID(), tabId: 1, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation, ...extra }] }
  });
  assert.equal((await h.execute(command('getDialog'))).exists, false);
  h.listeners.debugEvent({tabId: 1}, 'Page.javascriptDialogOpening', {
    type: 'prompt', message: 'Name?', defaultPrompt: 'default'
  });
  const read = await h.execute(command('getDialog'));
  assert.equal(read.dialog.defaultPrompt, 'default');
  const dialogId = read.dialog.dialogId;
  assert.equal((await h.execute(command('handleDialog', {dialogId, accept: false, promptText: 'x'}))).errorCode, 'validation_failed');
  assert.equal((await h.execute(command('handleDialog', {dialogId, accept: true, promptText: ''}))).success, true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].promptText, '');
  h.listeners.debugEvent({tabId: 1}, 'Page.javascriptDialogOpening', {type: 'alert', message: 'Notice'});
  assert.equal((await h.execute(command('getDialog'))).dialog.type, 'alert');
  h.listeners.debugEvent({tabId: 1}, 'Page.javascriptDialogClosed', {result: true});
  assert.equal((await h.execute(command('getDialog'))).exists, false);
});


test('keyboard combinations preserve CDP modifier flags and release every key', async () => {
  const calls = [];
  const h = createHarness({ count: 1, debuggerCommand: async (target, method, params) => {
    if (method === 'Input.dispatchKeyEvent') calls.push(params);
    return {};
  } });
  await h.message('authorizeTab', 1);
  const press = async key => h.execute({
    commandId: crypto.randomUUID(), tabId: 1, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation: 'pressKey', key }] }
  });
  for (const key of ['Space', 'Control+Space', 'Control+V', 'Shift+ArrowDown',
    'Control+Shift+Z', 'Meta+A', 'Alt+ArrowLeft', 'Shift+Tab']) {
    calls.length = 0;
    const result = await press(key);
    assert.equal(result.success, true, key + ': ' + result.error);
    assert.equal(calls.at(-1).type, 'keyUp');
    assert.equal(calls.at(-1).modifiers, 0);
    assert.equal(calls.some(event => event.type === 'rawKeyDown' || event.type === 'keyDown'), true);
    if (key.startsWith('Control+')) {
      assert.equal(calls.some(event => event.modifiers & 2), true);
    }
    if (key.startsWith('Meta+')) {
      assert.equal(calls.some(event => event.modifiers & 4), true);
    }
  }
  calls.length = 0;
  assert.equal((await press('Control+NoSuchKey')).errorCode, 'unsupported_action');
  assert.equal(calls.length, 0);
  assert.equal((await press('Control+Control+V')).errorCode, 'validation_failed');
  assert.equal(calls.length, 0);
});

test('keyboard cleans up modifier after debugger key failure', async () => {
  const calls = [];
  const h = createHarness({ count: 1, debuggerCommand: async (target, method, params) => {
    if (method === 'Input.dispatchKeyEvent') {
      calls.push(params);
      if (params.key === 'v' && params.type === 'rawKeyDown') throw Error('Simulated input failure');
    }
    return {};
  } });
  await h.message('authorizeTab', 1);
  const result = await h.execute({
    commandId: 'fail-key', tabId: 1, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation: 'pressKey', key: 'Control+v' }] }
  });
  assert.equal(result.success, false);
  assert.equal(calls.at(-1).key, 'Control');
  assert.equal(calls.at(-1).type, 'keyUp');
  assert.equal(calls.at(-1).modifiers, 0);
});

test('mouse clicks and drags use CDP modifier flags without persistent key state', async () => {
  const events = [];
  const h = createHarness({ count: 1, debuggerCommand: async (target, method, params) => {
    if (method === 'Input.dispatchMouseEvent') events.push(params);
    return {};
  } });
  await h.message('authorizeTab', 1);
  const command = (operation, extra) => ({
    commandId: crypto.randomUUID(), tabId: 1, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation, ...extra }] }
  });
  const click = await h.execute(command('clickLocator', {
    selector: '#one', modifiers: ['Control', 'Shift']
  }));
  assert.equal(click.success, true, click.error);
  assert.equal(events.filter(x => x.type === 'mousePressed' || x.type === 'mouseReleased').every(x => x.modifiers === 10), true);
  events.length = 0;
  const ordinary = await h.execute(command('clickLocator', { selector: '#one', modifiers: [] }));
  assert.equal(ordinary.success, true);
  assert.equal(events.every(x => x.modifiers === 0), true);
  events.length = 0;
  const drag = await h.execute(command('dragLocatorTo', {
    sourceSelector: '#one', targetSelector: '#two', button: 'left', moveSteps: 2,
    modifiers: ['Control']
  }));
  assert.equal(drag.success, true, drag.error);
  assert.equal(events.filter(x => x.type === 'mousePressed').every(x => x.modifiers === 2), true);
  events.length = 0;
  assert.equal((await h.execute(command('clickLocator', {
    selector: '#one', modifiers: ['Unknown']
  }))).errorCode, 'validation_failed');
  assert.equal(events.length, 0);
});

test('clipboard tools return actual page Clipboard API results and report denial', async () => {
  const expressions = [];
  const h = createHarness({ count: 1, debuggerCommand: async (target, method, params) => {
    if (method === 'Runtime.evaluate') {
      expressions.push(params.expression);
      if (params.expression.includes('readText')) return { result: { value: 'copied text' } };
      return { result: { value: true } };
    }
    return {};
  } });
  await h.message('authorizeTab', 1);
  const command = (operation, text) => ({
    commandId: crypto.randomUUID(), tabId: 1, action: 'executePlan',
    plan: { steps: [{ kind: 'debugger', operation, ...(text == null ? {} : { text }) }] }
  });
  const read = await h.execute(command('readClipboardText'));
  assert.equal(read.success, true);
  assert.equal(read.text, 'copied text');
  const write = await h.execute(command('writeClipboardText', 'hello " world'));
  assert.equal(write.success, true);
  assert.equal(expressions.some(x => x.includes('hello \\" world')), true);
  const denied = createHarness({ count: 1, debuggerCommand: async (target, method) => {
    if (method === 'Runtime.evaluate')
      return { exceptionDetails: { text: 'NotAllowedError' } };
    return {};
  } });
  await denied.message('authorizeTab', 1);
  assert.equal((await denied.execute(command('readClipboardText'))).errorCode, 'clipboard_access_denied');
});
