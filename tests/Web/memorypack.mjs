// Run against the generated MemoryPack starter with Node 22 or later.
import assert from "node:assert/strict"
import { test } from "node:test"
import { pathToFileURL } from "node:url"
import { join } from "node:path"

const { memoryPackSerializer: codec } = await import(pathToFileURL(join(process.argv[2], "lakona.js")))
assert(codec, "Generate the Web starter with --serializer memorypack")
const login = { ServiceId: 1, MethodId: 1, Kind: "request" }
const input = { ...login, MethodId: 2 }
const world = { ...login, Kind: "notification" }
const bytes = hex => Buffer.from(hex, "hex")

test("matches .NET MemoryPack version-tolerant member sizes and string encodings", () => {
  const vectors = [
    ["", "010400000000"],
    ["🎮ab玩家", "0114f3ffffff06000000f09f8eae6162e78ea9e5aeb6"],
    ["a".repeat(120), "0184800087ffffff78000000" + "61".repeat(120)],
    ["a".repeat(65536), "018208000100fffffeff00000100" + "61".repeat(65536)]
  ]
  for (const [PlayerName, hex] of vectors) {
    const data = codec.encode({PlayerName}, login)
    assert.deepEqual(Buffer.from(data), bytes(hex))
    assert.deepEqual(codec.decode(data, login), {PlayerName})
  }
  assert.deepEqual(codec.decode(bytes("0106010000002d4e"), login), {PlayerName:"中"})
  assert.deepEqual(codec.decode(bytes("02040200000000abcd"), login), {PlayerName:""})
})

test("resolves the schema by payload direction and preserves Int64", () => {
  const move = {DirectionX: 1, DirectionY: -0.5}
  assert.deepEqual(Buffer.from(codec.encode(move, input)), bytes("0204040000803f000000bf"))
  const snapshot = {
    Tick: "9223372036854775807", Width: 10, Height: 3, Players: [], Monsters: [], Bullets: []
  }
  assert.deepEqual(codec.decode(codec.encode(snapshot, world), world), snapshot)
  assert.throws(() => codec.encode({...snapshot, Tick: "9223372036854775808"}, world))
})

test("rejects invalid headers, inconsistent lengths, invalid strings, trailing data and unknown routes", () => {
  for (const vector of ["", "0104", "01ff", "010500000000", "010400000000ff", "0109feffffff01000000ff"])
    assert.throws(() => codec.decode(bytes(vector), login))
  assert.throws(() => codec.encode({}, {...input, ServiceId: 99}), {Kind: "UnknownContract"})
})
