// Lakona Web client. Generated from Shared. Changes will be overwritten.
const utf8 = new TextEncoder()
const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true })
const maxFrame = 64 * 1024 * 1024
const empty = new Uint8Array()

export const jsonSerializer = Object.freeze({
  encode(value) {
    const json = JSON.stringify(value)
    if (json === undefined) throw new TypeError("Expected a JSON value")
    return utf8.encode(json)
  },
  decode(bytes) { return JSON.parse(decoder.decode(bytes)) }
})

function bytesOf(value) {
  if (!(value instanceof Uint8Array)) throw new TypeError("Expected Uint8Array")
  return value
}

export class RpcError extends Error {
  constructor(status, message) {
    super(message || "RPC status " + status)
    this.status = status
  }
}

export class ClientError extends Error {
  constructor(kind, message, cause) {
    super(message || kind, { cause })
    this.name = "ClientError"
    this.Kind = kind
  }
}

class ProtocolError extends ClientError {
  constructor(message, cause) { super("ProtocolError", message, cause) }
}

function milliseconds(value) {
  if (!Number.isInteger(value) || value < 1 || value > 2147483647)
    throw new RangeError("Timeout must be an integer between 1 and 2147483647 ms")
  return value
}

function abortReason(signal) {
  return signal.reason ?? new DOMException("Aborted", "AbortError")
}

// Browser timer delays use a signed 32-bit millisecond count. A slice wakeup
// can run late, so each slice measures against the same monotonic deadline.
function schedule(action, delay) {
  const due = performance.now() + delay
  let timer
  function arm(left) {
    timer = setTimeout(() => {
      const remaining = due - performance.now()
      if (remaining > 0) arm(remaining)
      else action()
    }, Math.min(2147483647, Math.ceil(left)))
  }
  arm(delay)
  return () => clearTimeout(timer)
}

function durationMs(ticks) {
  return Number((ticks + 9999n) / 10000n)
}

function deadline(task, timeout, signal, error) {
  return new Promise((resolve, reject) => {
    const abort = () => finish(reject, abortReason(signal))
    const timer = setTimeout(() => finish(reject, error), timeout)
    function finish(done, value) {
      clearTimeout(timer)
      signal?.removeEventListener("abort", abort)
      done(value)
    }
    signal?.addEventListener("abort", abort, { once: true })
    if (signal?.aborted) abort()
    Promise.resolve(task).then(value => finish(resolve, value), reason => finish(reject, reason))
  })
}
function check(ok, message = "Malformed Lakona frame") {
  if (!ok) throw new ProtocolError(message)
}

function join(...parts) {
  const result = new Uint8Array(parts.reduce((n, p) => n + p.length, 0))
  let at = 0
  for (const part of parts) {
    result.set(part, at)
    at += part.length
  }
  return result
}

function int(value) {
  const bytes = new Uint8Array(4)
  new DataView(bytes.buffer).setUint32(0, value)
  return bytes
}

function long(value) {
  const bytes = new Uint8Array(8)
  new DataView(bytes.buffer).setBigInt64(0, value)
  return bytes
}

const block = bytes => join(int(bytes.length), bytes)
const text = value => block(utf8.encode(value))
const control = (kind, version) => join(int(0x4c4b4943), Uint8Array.of(1, kind), int(version))

class Reader {
  constructor(bytes, kind) {
    this.bytes = bytes
    this.view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength)
    this.at = 0
    if (kind) check(bytes.length <= 65536 && this.int() === 0x4c4b4943 && this.byte() === 1 && this.byte() === kind)
  }

  take(n) {
    check(n >= 0 && this.at + n <= this.bytes.length)
    this.at += n
    return this.at - n
  }

  byte() { return this.view.getUint8(this.take(1)) }
  short() { return this.view.getInt16(this.take(2)) }
  int() { return this.view.getInt32(this.take(4)) }
  long() { return this.view.getBigInt64(this.take(8)) }
  block(n = this.int()) { return this.bytes.subarray(this.take(n), this.at) }
  string() { return decoder.decode(this.block()) }
  optional() {
    const n = this.int()
    return n === -1 ? null : decoder.decode(this.block(n))
  }
  durationTicks() {
    const ticks = this.long()
    const utcTicks = 621355968000000000n + BigInt(Date.now()) * 10000n
    check(ticks > 0n && ticks <= 3155378975999999999n - utcTicks, "Invalid Game deadline")
    return ticks
  }
  end() { check(this.at === this.bytes.length) }
}

// The prefix can span WebSocket messages. Fill each body once even with tiny fragments.
class Frames {
  buffer = new Uint8Array(4)
  used = 0
  header = true;

  *read(bytes) {
    while (bytes.length) {
      const count = Math.min(this.buffer.length - this.used, bytes.length)
      this.buffer.set(bytes.subarray(0, count), this.used)
      this.used += count
      bytes = bytes.subarray(count)
      if (this.used < this.buffer.length) break
      const full = this.buffer
      this.used = 0
      if (this.header) {
        const length = new DataView(full.buffer).getUint32(0)
        check(length > 0 && length <= maxFrame)
        this.header = false
        this.buffer = new Uint8Array(length)
      } else {
        this.header = true
        this.buffer = new Uint8Array(4)
        yield full
      }
    }
  }
}

class Connection {
  frames = new Frames()
  pending = new Map()
  lifetime = new AbortController()
  next = 0
  closed = false
  queuedBytes = 0
  queue = []
  draining = false

  constructor(options, push, stopped, trace) {
    this.push = push
    this.stopped = stopped
    this.trace = trace
    this.codec = options.frameCodec
    this.opened = new Promise((resolve, reject) => {
      this.resolveOpen = resolve
      this.rejectOpen = reject
    })
  }

  // The client publishes this candidate before invoking any adapter code.
  // Defer cleanup through reentrant setters until they relinquish the socket.
  attach(options) {
    this.installing = true
    try {
      const socket = this.socket = options.webSocketFactory ? options.webSocketFactory(options.url) : new WebSocket(options.url)
      if (this.closed) return
      socket.binaryType = "arraybuffer"
      if (this.closed) return
      socket.onopen = this.resolveOpen
      if (this.closed) return
      socket.onerror = () => this.remoteClose(new ClientError("Disconnected", "WebSocket failed"))
      if (this.closed) return
      socket.onclose = event => {
        const error = new ClientError("Disconnected", event.reason || "WebSocket closed")
        error.CloseCode = event.code
        this.remoteClose(error)
      }
      if (this.closed) return
      socket.onmessage = ({ data }) => this.enqueue(data)
    } catch (error) {
      this.close(error)
    } finally {
      this.installing = false
      if (this.closed) this.releaseSocket()
    }
  }

  enqueue(data) {
    if (this.closed || this.remoteError) return
    if (!(data instanceof ArrayBuffer) || data.byteLength + this.queuedBytes > maxFrame + 4 || this.queue.length >= 4096) {
      this.close(new ProtocolError("Invalid WebSocket message or inbound queue overflow"))
      return
    }
    this.queue.push(data)
    this.queuedBytes += data.byteLength
    if (!this.draining) void this.drain()
  }

  remoteClose(error) {
    if (this.closed || this.remoteError) return
    // Remote closure follows bytes already delivered to the adapter. Local
    // disposal and protocol faults still stop dispatch immediately.
    this.remoteError = error
    if (!this.draining) this.close(error)
  }

  async drain() {
    this.draining = true
    try {
      while (this.queue.length && !this.closed) {
        const data = this.queue.shift()
        this.queuedBytes -= data.byteLength
        for (const frame of this.frames.read(new Uint8Array(data))) {
          if (this.closed) return
          // Resolve the public RPC promise directly. Yield between frames for
          // its first continuation, but never await a business callback.
          const envelope = this.codec ? bytesOf(this.codec.decode(frame)) : frame
          check(envelope.length > 0 && envelope.length <= maxFrame)
          this.trace?.({ Kind: "Received", Bytes: frame.length, FrameType: envelope[0] })
          await this.receive(new Reader(envelope))
        }
      }
    } catch (error) {
      this.close(error instanceof ClientError ? error : new ProtocolError(error.message, error))
    } finally {
      this.draining = false
      if (this.remoteError) this.close(this.remoteError)
    }
  }

  send(frame) {
    if (this.closed || this.remoteError || this.socket.readyState !== 1) throw new ClientError("Disconnected")
    const type = frame[0]
    if (frame.length > maxFrame) throw new ClientError("Overloaded", "RPC envelope too large")
    if (this.codec) frame = bytesOf(this.codec.encode(frame))
    if (!frame.length || frame.length > maxFrame || this.socket.bufferedAmount + frame.length > maxFrame)
      throw new ClientError("Overloaded", "WebSocket send limit exceeded")
    this.socket.send(block(frame))
    this.trace?.({ Kind: "Sent", Bytes: frame.length, FrameType: type })
  }

  call(service, method, payload, timeout, signal, decode) {
    return new Promise((resolve, reject) => {
      if (signal?.aborted) throw abortReason(signal)
      if (this.pending.size >= 4096) throw new ClientError("Overloaded", "Too many pending calls")
      do { this.next = (this.next + 1) >>> 0 } while (this.pending.has(this.next))
      const id = this.next
      const abort = () => this.finish(id, "Canceled")?.reject(abortReason(signal))
      const cancelTimer = schedule(() => this.finish(id, "Timeout")?.reject(new ClientError("Timeout", "RPC timed out")), timeout)
      this.pending.set(id, { resolve, reject, cancelTimer, signal, abort, decode, service, method, started: performance.now() })
      try {
        signal?.addEventListener("abort", abort, { once: true })
        this.send(join(Uint8Array.of(1), int(id), int(service), int(method), block(payload)))
      } catch (error) {
        this.finish(id)
        reject(error)
      }
    })
  }

  finish(id, outcome = "Failed", status) {
    const call = this.pending.get(id)
    if (call) {
      this.pending.delete(id)
      this.trace?.({ Kind: "Call", ServiceId: call.service, MethodId: call.method, RequestId: id,
        Status: status, Outcome: outcome, DurationMs: performance.now() - call.started, Pending: this.pending.size })
      call.cancelTimer()
      call.signal?.removeEventListener("abort", call.abort)
    }
    return call
  }

  receive(r) {
    switch (r.byte()) {
      case 2: {
        const id = r.int() >>> 0
        const status = r.byte()
        const payload = r.block()
        const error = r.byte() ? r.string() : null
        r.end()
        const call = this.finish(id, status ? "RpcError" : "Response", status)
        if (!call) return
        if (status) call.reject(new RpcError(status, error))
        else {
          try { call.resolve(call.decode ? call.decode(payload) : payload) }
          catch (cause) { call.reject(new ClientError("DecodeFailed", "Invalid RPC response", cause)) }
        }
        return
      }
      case 3: {
        const service = r.int(), method = r.int(), count = r.int()
        check(count === 0 || count === 1)
        const metadata = count ? { type: r.string(), bytes: r.block() } : null
        check(!metadata || metadata.type.length > 0, "Push metadata type is required")
        const payload = r.block()
        r.end()
        return this.push(this, service, method, payload, metadata)
      }
      case 4:
        this.send(join(Uint8Array.of(5), r.block(8)))
        break
      case 5:
        if (r.long() === this.ping) {
          clearTimeout(this.pongTimeout)
          this.ping = undefined
        }
        break
      default: throw new ProtocolError("Unknown frame type")
    }
    r.end()
  }

  keepAlive(config) {
    if (!config) return
    const interval = milliseconds(config.intervalMs), timeout = milliseconds(config.timeoutMs)
    this.keepAliveTimer = setInterval(() => {
      if (this.closed || this.ping !== undefined) return
      this.ping = BigInt(Date.now()) * 10000n + 621355968000000000n
      this.pongTimeout = setTimeout(() => this.close(new ClientError("KeepAliveTimeout")), timeout)
      try { this.send(join(Uint8Array.of(4), long(this.ping))) }
      catch (error) { this.close(error) }
    }, interval)
  }

  close(error) {
    if (this.closed) return
    this.closed = true
    this.error = error
    clearInterval(this.keepAliveTimer)
    clearTimeout(this.pongTimeout)
    this.cancelHeartbeat?.()
    this.cancelDeadline?.()
    this.queue.length = 0
    this.lifetime.abort(error)
    if (!this.installing) this.releaseSocket()
    this.rejectOpen(error)
    for (const id of this.pending.keys()) this.finish(id).reject(error)
    this.stopped(this, error)
  }

  releaseSocket() {
    if (!this.socket) return
    for (const name of ["onmessage", "onerror", "onopen", "onclose"]) {
      try { this.socket[name] = null } catch { /* Even a partially installed adapter must close. */ }
    }
    try { this.socket.close() } catch { /* Pending calls must still settle. */ }
  }
}
