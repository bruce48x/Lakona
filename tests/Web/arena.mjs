// Run with Node 22+ against a running Web starter. No npm install required.
import assert from "node:assert/strict"
import { readFile } from "node:fs/promises"
import { join } from "node:path"
import { pathToFileURL } from "node:url"
import { setTimeout as delay } from "node:timers/promises"

const root = process.argv[2]
if (!root) throw new Error("Pass the generated Client directory")
const port = Number(process.argv[3] ?? 20000)
assert(Number.isInteger(port) && port > 0 && port <= 65535, "Expected a loopback port")
const { LakonaGameClient } = await import(pathToFileURL(join(root, "lakona.js")))
const declarations = await readFile(join(root, "lakona.d.ts"), "utf8")
assert.match(declarations, /"PlayerId": string/)
assert.match(declarations, /"LoginAsync"\(request: LoginRequest, options\?: CallOptions\): Promise<LoginReply>/)

const sockets = []
const original = globalThis.WebSocket
globalThis.WebSocket = class extends original {
  constructor(url) {
    super(url)
    sockets.push(this)
  }
}

async function until(condition) {
  const deadline = performance.now() + 6000
  while (!condition()) {
    if (performance.now() > deadline) throw new Error("Timed out waiting for " + condition)
    await delay(25)
  }
}

function player() {
  const states = []
  const peer = { states, saved: new Map() }
  peer.client = new LakonaGameClient({
    url: `ws://127.0.0.1:${port}/ws`,
    cursorStore: {
      load(id) { return peer.saved.get(id) },
      save(id, sequence) { peer.saved.set(id, sequence) }
    },
    onStateChanged: state => states.push(state)
  }, {
    OnWorldUpdated(world) { peer.world = world }
  })
  return peer
}

const a = player(), b = player()
try {
  await a.client.ConnectAsync()
  assert.equal(a.client.Snapshot.Phase, "Ready")
  assert(a.client.SessionResumeWindow > 0)
  await b.client.ConnectAsync()
  const game = a.client.Api.Shared.Game
  const login = await game.LoginAsync({ PlayerName: "WebAlpha" })
  assert.equal(login.Success, true)
  const session = a.client.Snapshot
  assert.equal(session.Phase, "Active")
  assert(session.SessionId)
  assert.equal(typeof login.PlayerId, "string")
  const other = await b.client.Api.Shared.Game.LoginAsync({ PlayerName: "WebBravo" })
  assert.equal(other.Success, true)
  const position = peer => peer.world?.Players.find(p => p.PlayerId === login.PlayerId)?.X
  await until(() => position(b) !== undefined)
  const start = position(b)
  await game.SubmitInputAsync({ DirectionX: start > 16 ? -1 : 1, DirectionY: 0 })
  await until(() => position(b) !== start && position(b) !== undefined)
  const before = BigInt(a.client.Snapshot.LastReliableSequence)
  if (a.client.ReliablePushEnabled) {
    assert(before > 0n)
    await until(() => BigInt(a.saved.get(session.SessionId) ?? 0) >= before)
  }
  sockets[0].close()
  await until(() => a.states.includes("Reconnecting") && a.client.IsConnected)
  a.world = undefined
  assert.equal(a.client.Snapshot.SessionId, session.SessionId)
  await game.SubmitInputAsync({ DirectionX: 0, DirectionY: 0 }, { timeoutMs: 5000 })
  await until(() => position(a) !== undefined)
  if (a.client.ReliablePushEnabled) {
    await until(() => BigInt(a.saved.get(session.SessionId)) > before)
    console.log("PASS: reliable cursor advanced across reconnect")
  }
  assert.equal(sockets.length, 3)
  console.log("PASS: two players, input, push, reconnect and resumed session")
} finally {
  await Promise.all([a.client.DisposeAsync(), b.client.DisposeAsync()])
  globalThis.WebSocket = original
}
