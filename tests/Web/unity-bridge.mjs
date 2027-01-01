import assert from "node:assert/strict"
import { readFile } from "node:fs/promises"
import { test } from "node:test"
import { runInNewContext } from "node:vm"

// Use the shipped Emscripten library. Supply only the loader macros and a
// WebSocket host whose first close can be rejected or silently ignored.
const source = await readFile(new URL("../../src/Lakona.Rpc.Transport.WebSocket/Unity/Plugins/WebGL/LakonaWebSocket.jslib", import.meta.url), "utf8")
const library = source.replace(/\{\{\{ makeDynCall\('[^']+', '([^']+)'\) \}\}\}/g, "$1")

for (const openingClose of ["accepted", "rejected", "ignored"]) {
  test(`free detaches managed callbacks when opening close is ${openingClose}`, () => {
    const sockets = [], opened = []
    const context = {
      autoAddDeps() {}, mergeInto: Object.assign, LibraryManager: { library: {} },
      UTF8ToString: value => value,
      WebSocket: class {
        readyState = 0
        calls = 0
        constructor() { sockets.push(this) }
        close() {
          this.calls++
          if (this.readyState === 0) {
            if (openingClose === "rejected") throw Error("Handshake pending")
            if (openingClose === "ignored") return
          }
          this.readyState = 3
        }
      }
    }
    runInNewContext(library, context)
    const bridge = context.LibraryManager.library
    const manager = context.lakonaWebSocketManager = bridge.$lakonaWebSocketManager
    const connect = name => bridge.LakonaWebSocketConnect(7, "ws://localhost", 128,
      () => opened.push(name), assert.fail, assert.fail)
    connect("old")
    const [old] = sockets
    const stale = old.onopen
    bridge.LakonaWebSocketFree(7)
    bridge.LakonaWebSocketFree(7)
    assert.equal(manager.instances[7], undefined)
    assert.equal(old.calls, 1)
    assert.equal(old.onmessage, null)
    assert.equal(old.onerror, null)
    assert.equal(old.onclose, null)
    connect("current")
    stale()
    if (old.readyState === 0) {
      old.readyState = 1
      old.onopen?.()
      assert.equal(old.calls, 2)
    }
    assert.equal(old.readyState, 3)
    assert.equal(old.onopen, null)
    const current = sockets[1]
    current.readyState = 1
    current.onopen()
    assert.deepEqual(opened, ["current"])
    assert.equal(current.calls, 0)
    bridge.LakonaWebSocketFree(7)
    assert.equal(current.calls, 1)
  })
}
