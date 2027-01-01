const terminationReasons = ["ReplacedByNewLogin", "ServerShutdown", "Maintenance", "Unauthorized", "Policy", "StateLost", "Application"]
const recoveryStatuses = ["NotRequested", "Resumed", "StateLost", "StateRefreshRequired", "Terminated"]
const heartbeatStatuses = ["Ok", "StateLost", "Terminated", "StateRefreshRequired"]

function terminationNotice(payload) {
  const r = new Reader(payload, 7)
  const reason = r.int(), message = r.optional(), ticks = r.long(), offset = r.short()
  r.end()
  check(reason >= 0 && reason < terminationReasons.length && offset === 0 &&
    ticks >= 0n && ticks <= 3155378975999999999n, "Invalid termination notice")
  const utc = new Date(Number(ticks / 10000n) - 62135596800000).toISOString()
  return Object.freeze({
    Reason: terminationReasons[reason], Message: message, IssuedAt: utc, IssuedAtTicks: String(ticks)
  })
}

class SessionError extends ClientError {
  constructor(kind, message, termination, cause) {
    super(kind, message, cause)
    this.Termination = termination ?? null
  }
}

function validateStatus(statuses, status, expected, reason) {
  check(status >= 0 && status < statuses.length, "Unknown session status")
  if (status === expected) return
  const kind = statuses[status]
  if (kind === "Terminated")
    throw new SessionError(kind, reason, Object.freeze({
      Reason: "Application", Message: reason, IssuedAt: null, IssuedAtTicks: null
    }))
  if (kind === "StateLost" || kind === "StateRefreshRequired") throw new SessionError(kind, reason)
  throw new ProtocolError("Unexpected session status " + kind)
}

function sequenceOf(metadata, session) {
  check(metadata.type === "lakona.game.reliable-push" && session)
  const r = new Reader(metadata.bytes, 8)
  check(r.string() === session.id, "Session ID mismatch")
  const sequence = r.long()
  check(sequence > 0n && r.string().trim())
  r.end()
  if (sequence <= session.cursor) return null
  if (sequence !== session.cursor + 1n)
    throw new SessionError("StateRefreshRequired", "Reliable push sequence gap")
  return sequence
}

// A deadline ends the protocol wait, not the store operation. Serialize actual
// store calls by ID across journals, including unacknowledged session loads.
class CursorStorage {
  #tails = new Map()

  constructor(store) { this.store = store }

  run(id, operation, signal) {
    const task = (this.#tails.get(id) ?? Promise.resolve()).then(() => {
      if (signal?.aborted) throw abortReason(signal)
      return operation(this.store)
    })
    const finish = () => {
      if (this.#tails.get(id) === tail) this.#tails.delete(id)
    }
    // Failures belong to the individual caller. They cannot skip a later clear.
    const tail = task.then(finish, finish)
    this.#tails.set(id, tail)
    return task
  }

  async drain() {
    while (this.#tails.size) await Promise.all(this.#tails.values())
  }
}

// One journal per Game session. Reconnecting keeps its live cursor, replacing
// the session invalidates all old writes. No transport ticket leaves the client.
class CursorJournal {
  cursor = 0n
  saved = 0n
  writer = null
  lifetime = new AbortController()

  constructor(id, ticket, store, fail) {
    this.id = id
    this.ticket = ticket
    this.store = store
    this.fail = fail
  }

  async load(signal) {
    if (!this.store) return
    try {
      const timeout = new Error("Cursor load timed out")
      const read = this.store.run(this.id, store => store.load(this.id, signal), signal)
      const value = await deadline(read, 8000, signal, timeout)
      if (value == null) return
      if (typeof value !== "string" || !/^[0-9]{1,19}$/.test(value) || BigInt(value) > 9223372036854775807n)
        throw new RangeError("Invalid receive cursor")
      this.cursor = this.saved = BigInt(value)
    } catch (cause) {
      throw new SessionError("ReliablePushCursorLoadFailed", "Cannot load reliable push cursor", null, cause)
    }
  }

  accept(sequence) {
    this.cursor = sequence
    if (this.store && !this.writer) {
      this.writer = this.flush().catch(cause => {
        if (!this.lifetime.signal.aborted)
          this.fail(new SessionError("ReliablePushCursorSaveFailed", "Cannot save reliable push cursor", null, cause))
      }).finally(() => {
        this.writer = null
        if (!this.lifetime.signal.aborted && this.saved < this.cursor) this.accept(this.cursor)
      })
    }
  }

  async flush() {
    const signal = this.lifetime.signal
    for (let failures = 0; !signal.aborted && this.saved < this.cursor;) {
      const sequence = this.cursor
      const timeout = new Error("Cursor save timed out")
      try {
        const write = this.store.run(this.id, store => store.save(this.id, String(sequence), signal), signal)
        await deadline(write, 8000, signal, timeout)
        this.saved = sequence
        failures = 0
      } catch (error) {
        // A timed-out store may still be writing. Never start a competing write.
        if (signal.aborted || error === timeout || ++failures >= 3) throw error
        await new Promise(resolve => setTimeout(resolve, failures * 50))
      }
    }
  }

  retire(clear) {
    this.lifetime.abort()
    if (clear) return this.store?.run(this.id, store => store.clear?.(this.id))
  }
}
