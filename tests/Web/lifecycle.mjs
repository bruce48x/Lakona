// Run with Node 22+: node tests/Web/lifecycle.mjs <generated Web arena Client directory>
import assert from "node:assert/strict"
import { test, after, afterEach } from "node:test"
import { pathToFileURL } from "node:url"
import { join } from "node:path"
import { setTimeout as delay } from "node:timers/promises"

const { LakonaGameClient, RpcClient } = await import(pathToFileURL(join(process.argv[2], "lakona.js")))
const byte = n => Buffer.from([n])
function int(n) { const b = Buffer.alloc(4); b.writeInt32BE(n); return b }
function long(n) { const b = Buffer.alloc(8); b.writeBigInt64BE(n); return b }
const joinBytes = (...items) => Buffer.concat(items)
const block = data => joinBytes(int(data.length), data)
const text = s => block(Buffer.from(s))
const json = v => Buffer.from(JSON.stringify(v))
const control = (kind, ...fields) => joinBytes(int(0x4c4b4943), byte(1), byte(kind), ...fields)
const response = (id, payload) => block(joinBytes(byte(2), int(id), byte(0), block(payload), byte(0)))
const notify = (service, method, payload, meta = int(0)) =>
  block(joinBytes(byte(3), int(service), int(method), meta, block(payload)))
const tick = (n, reliable = false) => notify(1, 1, json({ Tick: String(n) }), reliable
  ? joinBytes(int(1), text("lakona.game.reliable-push"), block(control(8, text("S"), long(BigInt(n)), text("live"))))
  : int(0))
const established = notify(0, 5, control(9, text("S"), text("T")))
const terminated = notify(0, 4, control(7, int(2), text("Update"), long(621355968000000001n), Buffer.alloc(2)))
const helloTicks = (status, interval, window, timeout) => control(2, int(2), byte(1),
  long(window), long(interval), long(timeout), int(status), int(-1))
const hello = (status, interval = 60000, window = 3000) =>
  helloTicks(status, BigInt(interval) * 10000n, BigInt(window) * 10000n, BigInt(Math.max(5000, interval)) * 10000n)

let clients = [], sockets = []
const native = globalThis.WebSocket
globalThis.WebSocket = class {
  readyState = 1
  bufferedAmount = 0
  closeCount = 0
  requests = []
  constructor() { sockets.push(this); queueMicrotask(() => this.onopen?.()) }
  send(data) {
    const b = Buffer.from(data)
    assert.equal(b.readUInt32BE(), b.length - 4)
    this.requests.push({ id: b.readUInt32BE(5), service: b.readInt32BE(9), method: b.readInt32BE(13), payload: b.subarray(21) })
  }
  receive(...frames) {
    const data = Uint8Array.from(joinBytes(...frames))
    this.onmessage?.({ data: data.buffer })
  }
  drop() { this.onclose?.({ code: 1006, reason: "Network lost" }) }
  close() { this.closeCount++; this.readyState = 3 }
}
afterEach(async () => {
  await Promise.all(clients.map(c => c.DisposeAsync()))
  clients = []
  sockets = []
})
after(() => { globalThis.WebSocket = native })

async function until(condition) {
  const end = performance.now() + 2000
  while (!condition()) {
    if (performance.now() > end) throw new Error("Missing event: " + condition)
    await delay(2)
  }
}
function create(options = {}, callbacks = {}) {
  const client = new LakonaGameClient({ url: "ws://local.invalid", recoveryDelayMs: () => 1, ...options }, callbacks)
  clients.push(client)
  return client
}
async function connect(client, interval, window) {
  const connected = client.ConnectAsync()
  const socket = sockets.at(-1)
  await until(() => socket.requests.length)
  socket.receive(response(1, hello(0, interval, window)))
  await connected
  return socket
}
async function start(client) {
  const socket = await connect(client)
  socket.receive(established)
  await until(() => socket.requests.length === 2)
  assert.equal(socket.requests[1].method, 6)
  socket.receive(response(2, Buffer.alloc(0)))
  return socket
}

test("standalone RPC has no Game hello, uses custom codecs and reports metadata without payloads", async () => {
  const trace = [], calls = [], pushes = []
  let factoryUrl
  const client = new RpcClient({
    url: "ws://rpc.invalid",
    webSocketFactory(url) { factoryUrl = url; return new WebSocket(url) },
    serializer: {
      encode(value, ctx) { calls.push(ctx); return byte(value.PlayerName.length) },
      decode(bytes, ctx) { calls.push(ctx); return { Tick: String(bytes[0]) } }
    },
    frameCodec: {
      encode(bytes) { return Uint8Array.from([42, ...bytes]) },
      decode(bytes) { assert.equal(bytes[0], 42); return bytes.subarray(1) }
    },
    onDiagnostic(event) { trace.push(event) }
  }, { OnWorldUpdated(value) { pushes.push(value.Tick) } })
  clients.push(client)
  await client.ConnectAsync()
  assert.equal(factoryUrl, "ws://rpc.invalid")
  const socket = sockets.at(-1)
  assert.equal(socket.requests.length, 0)
  socket.send = data => {
    const wire = Buffer.from(data)
    assert.equal(wire.readUInt32BE(), wire.length - 4)
    assert.equal(wire[4], 42)
    assert.equal(wire[5], 1)
    assert.equal(wire.at(-1), 6)
  }
  const wrap = frame => block(joinBytes(byte(42), frame.subarray(4)))
  const request = client.Api.Shared.Game.LoginAsync({PlayerName: "secret"})
  socket.receive(wrap(response(1, byte(7))), wrap(notify(1, 1, byte(9))))
  assert.deepEqual(await request, {Tick: "7"})
  await until(() => pushes.length === 1)
  assert.deepEqual(pushes, ["9"])
  assert.deepEqual(calls.map(c => [c.Kind,c.ServiceId,c.MethodId]),
    [["request",1,1],["response",1,1],["notification",1,1]])
  assert(trace.some(e => e.Kind === "Call" && e.Pending === 0 && e.Status === 0 && e.DurationMs >= 0))
  assert(trace.every(Object.isFrozen))
  assert(!JSON.stringify(trace).includes("secret"))
})

// The same RPC v1 vectors exercised by RpcEnvelopeCodecTests in C#.
for (const [label, count, type, valid] of [
  ["opaque type", 1, "m", true],
  ["empty type", 1, "", false],
  ["unsupported count", 2, "m", false]
]) {
  test("standalone metadata accepts only valid envelopes: " + label, async () => {
    const received = []
    const client = new RpcClient({ url: "ws://local.invalid",
      onUnhandledNotification(info) { received.push(info) }
    })
    clients.push(client)
    await client.ConnectAsync()
    sockets.at(-1).receive(notify(2, 3, Buffer.from([0xaa, 0xbb]),
      joinBytes(int(count), text(type), block(byte(0x7f)))))
    await new Promise(resolve => setImmediate(resolve))
    assert.equal(client.IsConnected, valid)
    assert.equal(received.length, valid ? 1 : 0)
    if (!valid) assert.equal(client.Snapshot.Failure.Kind, "ProtocolError")
  })
}

test("standalone JSON handles encoded null notifications and results without disconnecting", async () => {
  const updates = []
  const client = new RpcClient({url: "ws://rpc.invalid"}, {OnWorldUpdated(value) { updates.push(value) }})
  clients.push(client)
  await client.ConnectAsync()
  const socket = sockets.at(-1)
  socket.receive(notify(1, 1, json(null)), tick(2))
  await until(() => updates.length === 2)
  assert.deepEqual(updates, [null, {Tick: "2"}])
  const next = client.Api.Shared.Game.LoginAsync({PlayerName: "reader"})
  await until(() => socket.requests.length === 1)
  socket.receive(response(socket.requests[0].id, json(null)))
  assert.equal(await next, null)
  assert(client.IsConnected)
})

test("standalone keepalive accepts a matching pong and times out an unanswered ping", async () => {
  let pings = 0
  const client = new RpcClient({url: "ws://rpc.invalid", keepAlive: {intervalMs: 5, timeoutMs: 25}})
  clients.push(client)
  await client.ConnectAsync()
  const socket = sockets.at(-1)
  socket.send = data => {
    assert.equal(data[4], 4)
    if (++pings === 1) socket.receive(block(joinBytes(byte(5), data.subarray(5))))
  }
  await until(() => client.ConnectionState === "Disconnected")
  assert.equal(client.Snapshot.Failure.Kind, "KeepAliveTimeout")
  assert.equal(pings, 2)
})

test("a fragmented batch interleaves push, direct await and push, including a nested RPC", async () => {
  const order = []
  const client = create({}, { Game: {
    async OnWorldUpdated({ Tick }) {
      order.push(Tick)
      if (Tick === "1") {
        await client.Api.Shared.Game.SubmitInputAsync({})
        order.push("nested")
      }
    }
  } })
  const socket = await connect(client)
  const pending = (async () => {
    const value = await client.Api.Shared.Game.LoginAsync({})
    order.push(value.PlayerId)
  })()
  const batch = joinBytes(tick(1), response(2, json({PlayerId: "response"})), tick(2), response(3, Buffer.alloc(0)))
  socket.receive(batch.subarray(0, 2))
  socket.receive(batch.subarray(2, 8))
  socket.receive(batch.subarray(8))
  await pending
  await until(() => order.includes("nested"))
  assert.deepEqual(order, ["1", "response", "2", "nested"])
})

test("cancellation, timeout, duplicate and late responses leave subsequent requests live", async () => {
  const client = create({ requestTimeoutMs: 30 })
  const socket = await connect(client)
  const game = client.Api.Shared.Game
  const controller = new AbortController()
  const aborted = game.LoginAsync({}, { signal: controller.signal })
  controller.abort()
  await assert.rejects(aborted, {name:"AbortError"})
  await assert.rejects(game.LoginAsync({}, { signal: controller.signal }), {name:"AbortError"})
  await assert.rejects(game.SubmitInputAsync({}, {timeoutMs: 2}), {Kind:"Timeout"})
  await assert.rejects(game.LoginAsync({}), {Kind:"Timeout"})
  const success = game.LoginAsync({}, {timeoutMs:500})
  socket.receive(response(2,json({})),response(3,Buffer.alloc(0)),response(4,json({})),response(5,json(7)),response(5,json(8)))
  assert.equal(await success,7)
  assert(client.IsConnected)
})

test("connect timeout, abort and disposal close pending work exactly once", async () => {
  const client = create({connectTimeoutMs: 5})
  await assert.rejects(client.ConnectAsync(), {Kind:"Timeout"})
  assert.equal(client.Snapshot.Failure.Kind, "Timeout")
  const next = create()
  const controller = new AbortController()
  const connecting = next.ConnectAsync({signal:controller.signal})
  controller.abort()
  await assert.rejects(connecting, {name:"AbortError"})
  assert.equal(next.Snapshot.Failure.Kind, "Canceled")
  const live = create()
  await connect(live)
  const pending = live.Api.Shared.Game.SubmitInputAsync({})
  await live.DisposeAsync()
  await assert.rejects(pending, {Kind:"Disposed"})
  assert.equal(live.Snapshot.Phase,"SignedOut")
})

for (const Client of [RpcClient, LakonaGameClient]) {
  for (const action of ["abort", "dispose", "setter", "reenter"]) {
    test(Client.name + " retains socket ownership through factory " + action, async () => {
      const controller = new AbortController(), states = []
      const rejected = Error("unsupported binaryType")
      const client = new Client({
        url: "ws://local.invalid", connectTimeoutMs: 200,
        onStateChanged(state) { states.push(state) },
        webSocketFactory(url) {
          const socket = new WebSocket(url)
          if (action === "abort") controller.abort()
          if (action === "dispose") void client.DisposeAsync()
          if (action === "setter") Object.defineProperty(socket, "binaryType", {
            set() { throw rejected }
          })
          if (action === "reenter") Object.defineProperty(socket, "onmessage", {
            set(handler) { if (handler) void client.DisposeAsync() }
          })
          return socket
        }
      })
      clients.push(client)
      const connecting = client.ConnectAsync({ signal: controller.signal })
      const disposed = action === "dispose" || action === "reenter"
      await assert.rejects(connecting, action === "abort" ? { name: "AbortError" }
        : disposed ? { Kind: "Disposed" } : rejected)
      assert.equal(client.ConnectionState, disposed ? "Disposed" : "Disconnected")
      assert(!states.includes("Connected"))
      await client.DisposeAsync()
      assert.equal(sockets[0].requests.length, 0)
      assert.equal(sockets[0].closeCount, 1)
      assert.equal(sockets[0].onopen, null)
    })
  }
}

test("a recovery factory can dispose without reopening or sending another hello", async () => {
  const states = []
  const client = create({
    onStateChanged(state) { states.push(state) },
    webSocketFactory(url) {
      const socket = new WebSocket(url)
      if (sockets.length === 2) void client.DisposeAsync()
      return socket
    }
  })
  const first = await start(client)
  first.drop()
  await until(() => states.includes("Disposed"))
  await client.DisposeAsync()
  assert.deepEqual(states, ["Connecting", "Connected", "Reconnecting", "Disposed"])
  assert.equal(sockets.length, 2)
  assert.equal(sockets[1].requests.length, 0)
  assert.equal(sockets[1].closeCount, 1)
})

for (const sameStack of [true, false]) {
  test("accepted frames precede remote close, same stack " + sameStack, async () => {
    const order = []
    const client = new RpcClient({
      url: "ws://local.invalid",
      onDisconnected() { order.push("closed") }
    }, { OnWorldUpdated({ Tick }) { order.push(Tick); return new Promise(() => {}) } })
    clients.push(client)
    await client.ConnectAsync()
    const socket = sockets.at(-1)
    const call = client.Api.Shared.Game.LoginAsync({}).then(value => order.push(value))
    const batch = joinBytes(tick(1), response(1, json("ok")), tick(2))
    socket.receive(batch.subarray(0, batch.length - 3))
    socket.receive(batch.subarray(batch.length - 3))
    if (!sameStack) await new Promise(resolve => setImmediate(resolve))
    socket.drop()
    await call
    await until(() => order.includes("closed"))
    assert.deepEqual(order, ["1", "ok", "2", "closed"])
  })
}

test("maintenance received before close wins over recovery", async () => {
  const client = create({}, { OnWorldUpdated() {} })
  const socket = await start(client)
  socket.receive(tick(1), terminated)
  socket.drop()
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(client.Snapshot.Phase, "Terminated")
  assert.equal(client.Snapshot.Termination.Reason, "Maintenance")
  assert.equal(sockets.length, 1)
})

test("local disposal, malformed messages and incomplete frames do not synthesize a response", async () => {
  for (const stop of ["dispose", "invalid", "partial", "overflow"]) {
    const client = new RpcClient({ url: "ws://local.invalid" }, { OnWorldUpdated() {} })
    clients.push(client)
    await client.ConnectAsync()
    const socket = sockets.at(-1)
    const pending = client.Api.Shared.Game.LoginAsync({})
    const result = response(1, json(7))
    socket.receive(tick(1), stop === "partial" ? result.subarray(0, -1) : result)
    if (stop === "dispose") void client.DisposeAsync()
    if (stop === "invalid") socket.onmessage({ data: "text" })
    if (stop === "overflow") for (let i = 0; i <= 4096; i++) socket.receive()
    socket.drop()
    await assert.rejects(pending, { Kind: stop === "dispose" ? "Disposed" :
      stop === "partial" ? "Disconnected" : "ProtocolError" })
    assert.equal(socket.closeCount, 1)
  }
})

test("heartbeat validation compares ticks before rounding and rejects impossible UTC deadlines", async () => {
  const max = 9223372036854775807n
  for (const [interval, window, timeout] of [[2n, 1n, 1n], [1n, max, 1n], [1n, 1n, max]]) {
    const client = create()
    const connecting = client.ConnectAsync()
    const socket = sockets.at(-1)
    await until(() => socket.requests.length)
    socket.receive(response(1, helloTicks(0, interval, window, timeout)))
    await assert.rejects(connecting, { Kind: "ProtocolError" })
    assert.equal(client.ConnectionState, "Disconnected")
    assert.equal(socket.closeCount, 1)
  }
})

test("long heartbeat and recovery timers use bounded slices of one deadline", async t => {
  const slice = 2147483647, budget = 60 * 86400000
  let now = 0
  const active = new Map()
  t.mock.method(performance, "now", () => now)
  t.mock.method(globalThis, "setTimeout", (callback, delay) => {
    assert(delay >= 0 && delay <= slice)
    active.set(callback, delay)
    return callback
  })
  t.mock.method(globalThis, "clearTimeout", timer => active.delete(timer))
  const advance = elapsed => {
    assert.equal(active.size, 1)
    const [[callback, delay]] = active
    assert(delay <= elapsed)
    now += elapsed
    active.delete(callback)
    callback()
  }
  const client = create({ recoveryDelayMs: () => budget })
  try {
    const socket = await connect(client, budget, budget)
    assert.equal(client.SessionResumeWindow, budget)
    socket.receive(established)
    await until(() => socket.requests.length === 2)
    socket.receive(response(2, Buffer.alloc(0)))
    await new Promise(resolve => setImmediate(resolve))
    advance(slice + 100)
    advance(slice)
    assert.equal(socket.requests.length, 2)
    advance(budget - now)
    assert.equal(socket.requests[2].method, 2)
    advance(slice)
    await new Promise(resolve => setImmediate(resolve))
    assert(client.IsConnected)
    socket.drop()
    advance(slice)
    advance(slice)
    assert.equal(sockets.length, 1)
    advance(budget - 2 * slice)
    assert.equal(client.Snapshot.Phase, "StateLost")
    assert.equal(active.size, 0)
  } finally { await client.DisposeAsync() }
})

test("cursor load gates ACK, retries serialize and coalesce, recovery deduplicates and confirms", async () => {
  const gate = Promise.withResolvers()
  const saves = [], values = [], states = []
  let active = 0
  const client = create({
    onStateChanged: state => states.push(state),
    cursorStore: {
      load: () => gate.promise,
      async save(id, sequence) {
        assert.equal(id, "S")
        assert.equal(++active, 1)
        saves.push(sequence)
        await delay(2)
        active--
        if (saves.length === 1) throw Error("Transient")
      }
    }
  }, { OnWorldUpdated(v) { values.push(v.Tick) } })
  const socket = await connect(client)
  socket.receive(established, tick(3,true), tick(4,true), tick(4,true), tick(5,true))
  await delay(5)
  assert.equal(socket.requests.length,1)
  assert.deepEqual(values,[])
  gate.resolve("3")
  await until(() => saves.length === 2 && !active)
  assert.deepEqual(saves, ["4","5"])
  assert.deepEqual(values, ["4","5"])
  assert.equal(client.Snapshot.LastReliableSequence,"5")
  assert(Object.isFrozen(client.Snapshot))
  socket.receive(response(2,Buffer.alloc(0)))
  socket.drop()
  await until(() => sockets[1]?.requests.length)
  assert.equal(client.Snapshot.Phase,"Reconnecting")
  const next = sockets[1]
  assert.equal(next.requests[0].payload.readBigInt64BE(-8 + next.requests[0].payload.length),5n)
  next.receive(response(1,hello(1)))
  await until(() => next.requests.length === 2)
  assert.equal(next.requests[1].method,2)
  assert(!client.IsConnected)
  next.receive(tick(5,true),tick(6,true),response(2,control(4,int(0),int(-1))))
  await until(() => client.IsConnected)
  assert.deepEqual(values,["4","5","6"])
  assert.equal(client.Snapshot.Phase,"Active")
  assert.deepEqual(states,["Connecting","Connected","Reconnecting","Connected"])
  next.receive(tick(8,true))
  await until(() => client.ConnectionState === "Disconnected")
  assert.equal(client.Snapshot.Phase,"RefreshRequired")
  assert.equal(client.Snapshot.LastReliableSequence,"6")
  assert.deepEqual(values,["4","5","6"])
})

test("invalid cursor or a canceled load cannot admit the session or acknowledge it", async () => {
  const client = create({ cursorStore: { load: () => "9223372036854775808", save() {} } })
  const socket = await connect(client)
  socket.receive(established)
  await until(() => client.Snapshot.Failure)
  assert.equal(client.Snapshot.Failure.Kind, "ReliablePushCursorLoadFailed")
  assert.equal(socket.requests.length, 1)

  const gate = Promise.withResolvers()
  let signal
  const next = create({ cursorStore: { load(id, token) { signal = token; return gate.promise }, save() {} } })
  const pending = await connect(next)
  pending.receive(established)
  await until(() => signal)
  const disposal = next.DisposeAsync()
  try {
    assert(signal.aborted)
    await assertPending(disposal)
    await assertPending(next.DisposeAsync())
  } finally { gate.resolve("9") }
  await disposal
  assert.equal(next.Snapshot.Phase, "SignedOut")
  assert.equal(pending.requests.length, 1)
})

async function assertPending(task) {
  // Let every microtask already eligible run, without a wall-clock race.
  assert.equal(await Promise.race([task.then(() => "settled"),
    new Promise(resolve => setImmediate(() => resolve("pending")))]), "pending")
}

test("terminal clear and disposal wait for the real save even after cancellation", async () => {
  const release = Promise.withResolvers(), cleanup = Promise.withResolvers()
  const events = [], errors = []
  const client = create({
    onError: error => errors.push(error),
    cursorStore: {
      load() {},
      async save(id, value, signal) {
        events.push("save")
        signal.addEventListener("abort", () => events.push("aborted"))
        await release.promise
        events.push("done")
      },
      async clear() {
        events.push("clear")
        await cleanup.promise
        throw Error("clear failed")
      }
    }
  }, { OnWorldUpdated() {} })
  const socket = await start(client)
  socket.receive(tick(1, true))
  await until(() => events.length)
  socket.receive(terminated)
  await until(() => events.includes("aborted"))
  const disposal = client.DisposeAsync()
  try {
    await assertPending(disposal)
    assert.deepEqual(events, ["save", "aborted"])
    release.resolve()
    await until(() => events.includes("clear"))
    assert.deepEqual(events, ["save", "aborted", "done", "clear"])
    await assertPending(client.DisposeAsync())
  } finally {
    release.resolve()
    cleanup.resolve()
  }
  await disposal
  assert.deepEqual(errors.map(e => e.message), ["clear failed"])
})

test("a replacement waits for the previous write to the same ID", async () => {
  const release = Promise.withResolvers()
  const events = []
  const client = create({
    cursorStore: {
      load() { events.push("read") },
      async save() { events.push("write"); await release.promise; events.push("done") }
    }
  }, { OnWorldUpdated() {} })
  const socket = await start(client)
  socket.receive(tick(1, true))
  await until(() => events.includes("write"))
  socket.receive(established)
  try {
    await new Promise(resolve => setImmediate(resolve))
    assert.deepEqual(events, ["read", "write"])
  } finally { release.resolve() }
  await until(() => socket.requests.length === 3)
  assert.deepEqual(events, ["read", "write", "done", "read"])
  assert.equal(client.Snapshot.LastReliableSequence, "1")
})

test("failed cursor writes stop recovery and report a structured failure after three attempts", async () => {
  let attempts = 0, disconnected
  const client = create({
    cursorStore: {load(){}, save(){ attempts++; throw Error("quota") }},
    onDisconnected(info){ disconnected = info }
  }, { OnWorldUpdated(){} })
  const socket = await start(client)
  socket.receive(tick(1,true))
  await until(() => disconnected)
  assert.equal(attempts,3)
  assert.equal(disconnected.Kind,"ReliablePushCursorSaveFailed")
  assert.equal(disconnected.SessionId,"S")
  assert.equal(disconnected.Snapshot.Failure.Kind,disconnected.Kind)
  assert.equal(disconnected.Snapshot.Phase,"ConnectionFailed")
  assert.equal(sockets.length,1)
})

test("terminal notice preserves reason and exact ticks and clears the right cursor", async () => {
  const cleared = []
  let info
  const client = create({
    cursorStore: {load(){}, save(){}, clear(id){cleared.push(id)}},
    onDisconnected(event){info = event}
  })
  const socket = await start(client)
  socket.receive(terminated)
  await until(() => info && cleared.length)
  assert.equal(info.Snapshot.Phase,"Terminated")
  assert.deepEqual(info.Snapshot.Termination, {
    Reason:"Maintenance", Message:"Update", IssuedAt:"1970-01-01T00:00:00.000Z", IssuedAtTicks:"621355968000000001"
  })
  assert.deepEqual(cleared,["S"])
})

test("rejected recovery, heartbeat refresh and resume expiry cannot reconnect", async () => {
  const client = create()
  const socket = await start(client)
  socket.drop()
  await until(() => sockets[1]?.requests.length)
  sockets[1].receive(response(1,hello(2)))
  await until(() => client.Snapshot.Phase === "StateLost")
  const other = create()
  const second = await connect(other,10)
  await until(() => second.requests.length === 2)
  second.receive(response(2,control(4,int(3),text("History lost"))))
  await until(() => other.Snapshot.Phase === "RefreshRequired")
  const last = create({ recoveryDelayMs: () => 500 })
  const third = await connect(last,60000,20)
  third.receive(established)
  await until(() => last.Snapshot.Phase === "Active")
  third.drop()
  await until(() => last.Snapshot.Phase === "StateLost")
})

test("diagnostics separate missing callbacks from sync and async failures without breaking delivery", async () => {
  const unhandled = [], errors = [], reports = []
  const client = create({
    onUnhandledNotification(context) { unhandled.push(context); throw Error("observer") },
    onNotificationError(context) { errors.push(context) },
    onError(error) { reports.push(error.message) }
  }, { OnWorldUpdated({Tick}) {
    if (Tick === "1") throw Error("sync")
    return Promise.reject(Error("async"))
  }})
  const socket = await start(client)
  socket.receive(tick(1,true),notify(8,3,json({})),tick(2,true))
  await until(() => errors.length === 2)
  assert.deepEqual(reports,["observer"])
  assert.equal(unhandled[0].ServiceId,8)
  assert.equal(unhandled[0].MethodId,3)
  assert.deepEqual(errors.map(e => [e.Service,e.Method,e.Error.message,e.Sequence]),
    [["Game","OnWorldUpdated","sync","1"],["Game","OnWorldUpdated","async","2"]])
  assert(client.IsConnected)
  assert.equal(client.Snapshot.LastReliableSequence,"2")
})
