// Run with Node 22+. Import the actual page scripts next to a controllable SDK.
import assert from "node:assert/strict"
import { copyFile, mkdtemp, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { pathToFileURL } from "node:url"
import { test } from "node:test"

const source = new URL("../../src/Lakona.ProjectSystem/Generation/Rendering/Client/Web/", import.meta.url)
const tick = () => new Promise(resolve => setImmediate(resolve))
const wait = () => {
  let resolve
  return { pending: new Promise(done => { resolve = done }), resolve }
}

async function load(t, script) {
  const root = await mkdtemp(join(tmpdir(), "lakona-page-"))
  t.after(() => rm(root, { recursive: true, force: true }))
  const page = join(root, "page.mjs")
  await copyFile(new URL(script, source), page)
  await writeFile(join(root, "lakona.js"), "export const LakonaGameClient = globalThis.MockClient")
  await writeFile(join(root, "lakona-connection.js"), "export const createClient = () => new globalThis.MockClient()")
  const controls = {}
  function querySelector(key) {
    return controls[key] ??= { value: "player", textContent: "", querySelector, getContext: () => ({ fillRect() {} }) }
  }
  const handlers = {}
  const peers = []
  const oldInterval = globalThis.setInterval
  globalThis.window = globalThis
  globalThis.document = { querySelector }
  globalThis.addEventListener = (name, handler) => { handlers[name] = handler }
  globalThis.setInterval = handler => { handlers.frame = handler }
  globalThis.MockClient = class {
    login = wait()
    input = wait()
    opened = wait()
    closed = 0
    IsConnected = true
    constructor(options, callbacks) { this.options = options; this.callbacks = callbacks; peers.push(this) }
    ConnectAsync() { return this.opened.pending }
    DisposeAsync() { this.closed++; return Promise.resolve() }
    Api = { Shared: { Game: { LoginAsync: () => this.login.pending, SubmitInputAsync: () => this.input.pending } } }
  }
  t.after(() => {
    globalThis.setInterval = oldInterval
    for (const key of ["window", "document", "addEventListener", "MockClient"]) delete globalThis[key]
  })
  await import(pathToFileURL(page))
  return { handlers, peers, form: querySelector("form"), button: querySelector("button"), status: querySelector("#status") }
}

const success = { Success: true, PlayerId: "1", World: { Tick: "1", Players: [], Monsters: [], Bullets: [] } }
test("minimal page replaces its connection only on persisted return", async t => {
  const { handlers, peers, status } = await load(t, "minimal.js")
  handlers.pageshow({ persisted: false })
  assert.equal(peers.length, 1)
  handlers.pagehide({ persisted: true })
  handlers.pageshow({ persisted: true })
  assert.equal(peers[0].closed, 1)
  peers[0].opened.resolve()
  await tick()
  assert.equal(status.textContent, "Connecting…")
  peers[1].opened.resolve()
  await tick()
  assert.equal(status.textContent, "Connected")
  handlers.pagehide({ persisted: false })
  assert.equal(peers[1].closed, 1)
})

for (const loggedIn of [false, true]) {
  test(`restoring during ${loggedIn ? "input" : "login"} ignores the discarded client`, async t => {
    const { handlers, peers, form, button, status } = await load(t, "main.js")
    const submit = () => form.onsubmit({ preventDefault() {} })
    const first = submit()
    const old = peers[0]
    old.opened.resolve()
    await tick()
    if (loggedIn) {
      old.login.resolve(success)
      await first
      assert.equal(form.hidden, true)
      handlers.keydown({ code: "KeyD" })
      void handlers.frame()
    }
    handlers.pagehide({ persisted: true })
    handlers.pageshow?.({ persisted: true })
    assert.equal(old.closed, 1)
    assert.equal(form.hidden, false)
    assert.equal(button.disabled, false)
    const next = submit()
    // A pageshow handler registered before this module may already have submitted.
    handlers.pageshow({ persisted: true })
    assert.equal(peers[1].closed, 0)
    old.login.resolve(success)
    old.input.resolve()
    old.options.onStateChanged("Disconnected")
    old.callbacks.OnWorldUpdated({ Tick: "999" })
    await first
    assert.equal(form.hidden, false)
    assert.equal(button.disabled, true)
    assert.notEqual(status.textContent, "Disconnected")
    peers[1].opened.resolve()
    peers[1].login.resolve(success)
    await next
    assert.equal(form.hidden, true)
    peers[1].callbacks.OnWorldUpdated({ ...success.World, Tick: "2" })
    let submitted
    peers[1].Api.Shared.Game.SubmitInputAsync = direction => { submitted = direction }
    await handlers.frame()
    assert.deepEqual(submitted, { DirectionX: 0, DirectionY: 0 })
    handlers.pagehide({ persisted: false })
    assert.equal(peers[1].closed, 1)
  })
}
