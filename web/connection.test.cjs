const { test } = require('node:test')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const vm = require('node:vm')
const { TextEncoder, TextDecoder } = require('node:util')

async function connectionPage() {
    const source = fs.readFileSync(__dirname + '/app.js', 'utf8')
    const section = source.slice(source.indexOf('// ---------- Program.cs:'), source.indexOf('// ---------- login.cs ----------'))
    const elements = new Map()
    const element = id => {
        if (!elements.has(id)) elements.set(id, { id, hidden: false, disabled: false, textContent: '', style: {} })
        return elements.get(id)
    }
    const requests = [], sockets = []
    let visibilityHandler
    let started = 0, reloaded = 0
    class FakeWebSocket {
        static OPEN = 1
        constructor() { this.readyState = 1; this.sent = []; sockets.push(this) }
        send(bytes) { this.sent.push(new TextDecoder().decode(bytes)) }
        close() { this.readyState = 3 }
        receive(message) { this.onmessage({ data: new TextEncoder().encode(message + '\n') }) }
    }
    const context = {
        $: element, createRsa: async () => ({ xml: 'test-key', decrypt: text => text }),
        WebSocket: FakeWebSocket, TextEncoder, TextDecoder,
        document: {
            visibilityState: 'visible', querySelector: () => element('login'), querySelectorAll: () => [],
            addEventListener(name, handler) { if (name === 'visibilitychange') visibilityHandler = handler }
        },
        location: { protocol: 'https:', host: 'chess.example', reload: () => { reloaded++ } },
        addEventListener() {}, innerWidth: 1000, innerHeight: 800, setTimeout() {},
        resetLoginPending() { element('loginbutton').disabled = false },
        startChess() { started++ },
        fetch: async (url, options) => { requests.push({ url, options }); return { ok: true } }
    }
    vm.runInNewContext(section + `
        globalThis.connectForTest = connect
        globalThis.setSigningOutForTest = value => { signingOut = value }
        globalThis.setFinishingLogoutForTest = value => { finishingLogout = value }
    `, context)
    await context.connectForTest()
    const socket = sockets[0]
    socket.onopen()
    return {
        socket, element, requests, started: () => started, reloaded: () => reloaded,
        setSigningOut: context.setSigningOutForTest, setFinishingLogout: context.setFinishingLogoutForTest,
        becomeVisible: () => visibilityHandler()
    }
}

test('a new page checks for a remembered login without reading its cookie', async () => {
    const page = await connectionPage()
    assert.deepEqual(page.socket.sent, ['public key:test-key\n', '###remembered-login###\n'])
    assert.equal(page.element('loginbutton').disabled, true)
    page.socket.receive('remembered login absent')
    assert.equal(page.element('loginbutton').disabled, false)
})

test('a restored login starts the game and keeps the live reconnect token separate', async () => {
    const page = await connectionPage()
    page.socket.receive('session:live-token')
    page.socket.receive('remembered login done')
    assert.equal(page.started(), 1)
    assert.equal(page.requests.length, 0)
})

test('the browser exchanges an issued credential for an HTTP-only cookie', async () => {
    const page = await connectionPage()
    page.socket.receive('remember:' + 'a'.repeat(64))
    await new Promise(resolve => setImmediate(resolve))
    assert.equal(page.requests.length, 1)
    assert.equal(page.requests[0].url, '/session')
    assert.equal(page.requests[0].options.method, 'POST')
    assert.equal(page.requests[0].options.body, 'a'.repeat(64))
})

test('an expired credential is cleared and ordinary login becomes available', async () => {
    const page = await connectionPage()
    page.socket.receive('remembered login expired')
    await new Promise(resolve => setImmediate(resolve))
    assert.equal(page.requests[0].options.method, 'DELETE')
    assert.equal(page.element('loginbutton').disabled, false)
})

test('a failed live reconnect reloads and falls back to remembered login', async () => {
    const page = await connectionPage()
    page.socket.receive('session:live-token')
    page.socket.receive('resume failed')
    assert.equal(page.reloaded(), 1)
})

test('a temporary authentication outage does not delete the saved cookie', async () => {
    const page = await connectionPage()
    page.socket.receive('remembered login unavailable')
    assert.equal(page.requests.length, 0)
    assert.equal(page.element('loginbutton').disabled, false)
})

test('after server-side revocation, sign-out clears the cookie and ends the live session', async () => {
    const page = await connectionPage()
    page.socket.receive('remembered logout done')
    await new Promise(resolve => setImmediate(resolve))
    assert.equal(page.requests[0].options.method, 'DELETE')
    assert.equal(page.socket.sent.at(-1), '###quit###\n')
    assert.equal(page.reloaded(), 1)
})

test('visibility reconnect permits retrying an interrupted sign-out', async () => {
    const page = await connectionPage()
    page.setSigningOut(true)
    page.element('signout').disabled = true
    page.becomeVisible()
    assert.equal(page.element('signout').disabled, false)
})

test('visibility changes do not reconnect while finalizing sign-out', async () => {
    const page = await connectionPage()
    page.setFinishingLogout(true)
    page.becomeVisible()
    assert.equal(page.socket.readyState, 1)
})
