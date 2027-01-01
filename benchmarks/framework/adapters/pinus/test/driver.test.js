const assert = require("node:assert/strict");
const { EventEmitter } = require("node:events");
const test = require("node:test");
const {
  classifyResponse,
  createPayload,
  quantizeUpperBound,
  measureClients,
  withClients,
  request
} = require("../dist/driver");
const { ownerNumber, targetKey, workerNode } = require("../dist/routing");

test("payload generation is deterministic at both version 1 sizes", () => {
  for (const size of [32, 256]) {
    const first = createPayload(20260715, 42, size);
    const second = createPayload(20260715, 42, size);
    assert.equal(first.length, size);
    assert.deepEqual(first, second);
  }
});

test("routed targets have stable ownership across both workers", () => {
  assert.equal(targetKey(256), "entity/0");
  assert.equal(ownerNumber("entity/0"), 2);
  assert.equal(workerNode("entity/1"), "worker-server-1");
  assert.deepEqual(new Set(Array.from({ length: 256 }, (_, index) => ownerNumber(targetKey(index)))), new Set([1, 2]));
});

test("response classification distinguishes every completed outcome", () => {
  const payload = createPayload(7, 9, 32);
  const valid = { requestId: 9, payload, terminalNode: "connector-server-1" };
  assert.equal(classifyResponse(valid, 9, payload), "succeeded");
  assert.equal(classifyResponse({ ...valid, code: 500 }, 9, payload), "rejected");
  assert.equal(classifyResponse({ ...valid, requestId: 10 }, 9, payload), "corrupt");
  assert.equal(classifyResponse({ ...valid, terminalNode: "wrong" }, 9, payload), "misrouted");
  assert.equal(
    classifyResponse({ ...valid, terminalNode: "worker-server-1" }, 9, payload, "worker-server-1"),
    "succeeded");
});

test("request uses the selected direct handler route", async () => {
  const client = new FakeClient();
  const pending = request(client, {}, 100, () => undefined, "connector.echoHandler.direct");
  assert.equal(client.route, "connector.echoHandler.direct");
  client.respond({ ok: true });
  await pending;
});

test("three-digit histogram buckets round upward deterministically", () => {
  assert.equal(quantizeUpperBound(999, 3), 999);
  assert.equal(quantizeUpperBound(1001, 3), 1010);
  assert.equal(quantizeUpperBound(21657, 3), 21700);
});

test("request separates a late response after timeout from duplicate completions", async () => {
  const client = new FakeClient();
  let duplicates = 0;
  await assert.rejects(
    request(client, {}, 5, () => duplicates++),
    error => error.constructor.name === "TimeoutError");
  client.respond({ ok: true });
  assert.equal(duplicates, 0);
});

test("overflow preserves real latency and duplicate callbacks are explicit", async () => {
  const client = new FakeClient();
  const input = command(10000, 10000);
  input.histogram.highestTrackableValue = 50;
  client.request = (_route, message, callback) => setTimeout(() => {
    const response = { ...message, terminalNode: "connector-server-1" };
    callback(response);
    callback(response);
  }, 150);
  const result = await measureClients([client], input);
  assert.ok(result.histogram.maximum > 50);
  assert.equal(result.histogram.overflowCount, 1);
  assert.equal(result.histogram.buckets[0].upperBound, 50);
  assert.equal(result.outcomes.duplicateResponses, 1);
  assert.match(result.metadata.duplicateObservation, /callback/);
});

test("request rejects when the native client disconnects", async () => {
  const client = new FakeClient();
  const pending = request(client, {}, 100);
  client.emit("disconnect");
  await assert.rejects(pending, error => error.constructor.name === "DisconnectError");
});

class FakeClient extends EventEmitter {
  request(route, _message, callback) {
    this.route = route;
    this.callback = callback;
  }

  respond(value) {
    this.callback(value);
  }
}

test("partial startup joins late handshakes and preserves every cleanup failure", async () => {
  const disposed = [];
  let late = false;
  const clients = Array.from({ length: 3 }, (_, i) => Object.assign(new FakeClient(), {
    init(_options, done) {
      if (i === 1) this.emit("io-error", new Error("connect"));
      else if (i === 2) setImmediate(() => { late = true; done(); });
      else done();
    },
    disconnect() {
      disposed.push([i, late]);
      if (i !== 1) throw new Error("cleanup " + i);
    }
  }));
  await assert.rejects(withClients(new URL("ws://localhost:1111"), 3, 1000, async () => assert.fail(),
    i => clients[i]), e => {
      assert.deepEqual(e.errors.map(error => error.message), ["connect", "cleanup 0", "cleanup 2"]);
      return true;
    });
  assert.deepEqual(disposed, [[0, true], [1, true], [2, true]]);
  clients.forEach(client => assert.equal(client.listenerCount("io-error"), 0));
});

test("startup timeout disconnects a client whose init never calls back", async () => {
  let closed = 0;
  const client = Object.assign(new FakeClient(), { init() {}, disconnect() { closed++; } });
  await assert.rejects(withClients(new URL("ws://localhost:1111"), 1, 10, async () => assert.fail(),
    () => client), /startup timed out/);
  assert.equal(closed, 1);
  assert.equal(client.listenerCount("io-error"), 0);
});

const command = (requestTimeoutMilliseconds, drainTimeoutMilliseconds) => ({
  schemaVersion: "1", caseId: "test", framework: "pinus", workload: "frontdoor.echo",
  payloadSize: 32, concurrency: 2, connectionCount: 2, seed: 7,
  timing: { warmupMilliseconds: 0, measurementMilliseconds: 100, requestTimeoutMilliseconds, drainTimeoutMilliseconds },
  histogram: { unit: "microseconds", lowestDiscernibleValue: 1, highestTrackableValue: 60000000, significantDigits: 3 },
  endpoints: {}
});

for (const drain of [true, false]) {
  test(`callback at the ${drain ? "drain" : "request"} deadline cannot beat a queued timer`, async t => {
    let now = 0n;
    t.mock.method(process.hrtime, "bigint", () => now);
    const client = new FakeClient();
    const pending = request(client, {}, 50, undefined, undefined, drain ? 20_000_000n : 80_000_000n);
    now = drain ? 20_000_000n : 50_000_000n;
    client.respond({ ok: true });
    await assert.rejects(pending, error => error.constructor.name === (drain ? "DrainCanceledError" : "TimeoutError"));
    assert.equal(client.listenerCount("disconnect"), 0);
  });

  test(`outstanding calls use the earlier ${drain ? "drain" : "request"} deadline`, { timeout: 5000 }, async () => {
    const clients = [new FakeClient(), new FakeClient()];
    const result = await measureClients(clients, command(drain ? 10000 : 50, drain ? 50 : 10000));
    assert.equal(result.outcomes.started, 2);
    assert.equal(result.outcomes.canceledAtDrain, drain ? 2 : 0);
    assert.equal(result.outcomes.timedOut, drain ? 0 : 2);
    assert.equal(result.outcomes.disconnected, 0);
    assert.equal(result.outcomes.completed, 0);
    assert.equal(result.histogram.totalCount, 0);
    clients.forEach(client => assert.equal(client.listenerCount("disconnect"), 0));
  });
}

test("response during drain still completes normally", { timeout: 5000 }, async () => {
  const client = new FakeClient();
  client.request = (_route, message, callback) => setTimeout(() => callback({
    ...message, terminalNode: "connector-server-1"
  }), 250);
  const result = await measureClients([client], command(10000, 10000));
  assert.equal(result.outcomes.started, 1);
  assert.equal(result.outcomes.succeeded, 1);
  assert.equal(result.outcomes.canceledAtDrain, 0);
  assert.equal(result.histogram.totalCount, 1);
});

test("drain cancellation detaches listeners and ignores a late response", { timeout: 5000 }, async () => {
  const client = new FakeClient();
  let duplicates = 0;
  await assert.rejects(request(client, {}, 10000, () => duplicates++, undefined,
    process.hrtime.bigint() + 20_000_000n), error => error.constructor.name === "DrainCanceledError");
  assert.equal(client.listenerCount("disconnect"), 0);
  client.respond({ ok: true });
  assert.equal(duplicates, 0);
});
