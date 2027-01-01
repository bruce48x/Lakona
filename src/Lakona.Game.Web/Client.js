// Shared transport and callback dispatcher. Only Game participates in session control.
class BrowserClient {
  #game
  #trace
  #session
  #cursors
  #disposal
  #connection
  #state = "Created"
  #phase = "SignedOut"
  #termination = null
  #failure = null
  #cancelRetry
  #until
  #callbacks
  #options
  #reliable = false
  #window = 0

  constructor(game, options, callbacks = {}) {
    this.#game = game
    if (game && options.cursorStore) this.#cursors = new CursorStorage(options.cursorStore)
    if (options.onDiagnostic) this.#trace = event =>
      queueMicrotask(() => this.#observe(options.onDiagnostic, Object.freeze(event)))
    this.#options = {
      ...options,
      serializer: options.serializer ?? jsonSerializer,
      connectTimeoutMs: milliseconds(options.connectTimeoutMs ?? 8000),
      requestTimeoutMs: milliseconds(options.requestTimeoutMs ?? 15000)
    }
    this.#callbacks = callbacks
    // Return Connection.call's Promise directly, without an extra async continuation.
    this.Api = createApi((service, method, request, isVoid, call = {}) => {
      try {
        if (call.signal?.aborted) throw abortReason(call.signal)
        if (!this.IsConnected) throw new ClientError("Disconnected", "Game client is not connected")
        const timeout = milliseconds(call.timeoutMs ?? this.#options.requestTimeoutMs)
        const serializer = this.#options.serializer
        const context = Kind => ({ ServiceId: service, MethodId: method, Kind })
        const payload = bytesOf(serializer.encode(request, context("request")))
        return this.#connection.call(service, method, payload, timeout, call.signal,
          isVoid ? () => undefined : bytes => serializer.decode(bytes, context("response")))
      } catch (error) { return Promise.reject(error) }
    })
  }

  get ConnectionState() { return this.#state }
  get IsConnected() { return this.#state === "Connected" }
  get ReliablePushEnabled() { return this.#reliable }
  get ReliablePushAckRequired() { return false }
  get SessionResumeWindow() { return this.#window }
  get Snapshot() {
    return Object.freeze({
      Phase: this.#phase,
      SessionId: this.#session?.id ?? null,
      LastReliableSequence: String(this.#session?.cursor ?? 0n),
      Termination: this.#termination,
      Failure: this.#failure
    })
  }

  #setState(state, phase, error) {
    this.#state = state
    this.#phase = phase
    this.#trace?.({ Kind: "State", State: state })
    const notify = this.#options.onStateChanged
    if (notify) queueMicrotask(() => this.#observe(notify, state, error))
  }

  #observe(fn, ...args) {
    try { Promise.resolve(fn(...args)).catch(error => this.#report(error)) }
    catch (error) { this.#report(error) }
  }

  #report(error) {
    try {
      if (this.#options.onError) Promise.resolve(this.#options.onError(error)).catch(e => console.error(e))
      else console.error(error)
    } catch (e) { console.error(e) }
  }

  async ConnectAsync({ signal, timeoutMs } = {}) {
    if (this.#state !== "Created") throw new Error("Create a new client to connect again")
    if (signal?.aborted) throw abortReason(signal)
    const timeout = milliseconds(timeoutMs ?? this.#options.connectTimeoutMs)
    this.#setState("Connecting", "Connecting")
    try {
      await this.#connect(false, timeout, signal)
    } catch (error) {
      if (this.#state === "Connecting") this.#disconnect(error, "ConnectFailed")
      throw error
    }
  }

  async #connect(recovering, timeout, signal) {
    const c = this.#connection = new Connection(this.#options,
      (...args) => this.#push(...args), (socket, error) => this.#stopped(socket, error), this.#trace)
    const cancel = () => c.close(abortReason(signal))
    const ensureCurrent = () => {
      if (c.closed) throw c.error
      if (c.remoteError) throw c.remoteError
      if (signal?.aborted) throw abortReason(signal)
      if (c !== this.#connection || this.#state !== (recovering ? "Reconnecting" : "Connecting"))
        throw new ClientError("Disposed")
    }
    signal?.addEventListener("abort", cancel, { once: true })
    c.cancelDeadline = schedule(() => c.close(new ClientError("Timeout", "Connection timed out")), timeout)
    try {
      if (signal?.aborted) cancel()
      else c.attach(this.#options)
      await c.opened
      ensureCurrent()
      c.open = true
      c.keepAlive(this.#options.keepAlive)
      ensureCurrent()
      if (!this.#game) {
        c.cancelDeadline()
        c.ready = true
        this.#setState("Connected", "Ready")
        return
      }
      let hello = control(1, 2)
      if (recovering)
        hello = join(hello, text(this.#session.ticket), long(this.#reliable ? this.#session.cursor : 0n))
      const r = new Reader(await c.call(0, 1, hello, timeout), 2)
      check(r.int() === 2, "Expected game handshake v2")
      const reliable = r.byte()
      check(reliable <= 1)
      const windowMs = durationMs(r.durationTicks())
      const interval = r.durationTicks(), heartbeatTimeout = r.durationTicks()
      check(heartbeatTimeout >= interval, "Heartbeat timeout is shorter than its interval")
      c.interval = durationMs(interval)
      c.timeout = durationMs(heartbeatTimeout)
      const status = r.int(), reason = r.optional()
      r.end()
      validateStatus(recoveryStatuses, status, recovering ? 1 : 0, reason)
      ensureCurrent()
      if (recovering) check(this.#reliable === !!reliable, "Resume policy changed")
      this.#reliable = !!reliable
      this.#window = windowMs
      c.cancelDeadline()
      c.ready = true
      if (recovering) {
        c.cancelDeadline = schedule(() => c.close(new SessionError("StateLost", "Resume window expired")),
          Math.max(0, this.#until - performance.now()))
        await this.#heartbeat(c)
        ensureCurrent()
        if (performance.now() >= this.#until) throw new SessionError("StateLost", "Resume window expired")
        c.cancelDeadline()
      }
      this.#setState("Connected", recovering ? "Active" : "Ready")
      this.#schedule(c)
    } catch (error) {
      c.close(error)
      throw error
    } finally {
      signal?.removeEventListener("abort", cancel)
    }
  }

  #schedule(c) {
    c.cancelHeartbeat = schedule(async () => {
      try {
        await this.#heartbeat(c)
        if (!c.closed) this.#schedule(c)
      } catch (error) {
        c.close(error instanceof SessionError || error instanceof ProtocolError
          ? error : new ClientError("HeartbeatFailed", error.message, error))
      }
    }, c.interval)
  }

  async #heartbeat(c) {
    let payload = control(3, 1)
    if (this.#session) payload = join(payload, text(this.#session.id))
    const r = new Reader(await c.call(0, 2, payload, c.timeout), 4)
    const status = r.int(), reason = r.optional()
    r.end()
    validateStatus(heartbeatStatuses, status, 0, reason)
  }

  #disconnect(error, fallback = "Disconnected") {
    if (this.#state === "Disconnected" || this.#state === "Disposed") return
    this.#cancelRetry?.()
    const kind = error instanceof ClientError ? error.Kind : error?.name === "AbortError" ? "Canceled" : fallback
    const phase = kind === "StateRefreshRequired" ? "RefreshRequired"
      : kind === "Terminated" || kind === "StateLost" ? kind : "ConnectionFailed"
    const session = this.#session
    if (phase !== "RefreshRequired") this.#session = undefined
    this.#termination = error?.Termination ?? null
    if (phase === "ConnectionFailed")
      this.#failure = Object.freeze({ Kind: kind, Message: error?.message || kind })
    this.#setState("Disconnected", phase, error)
    const info = Object.freeze({ Kind: kind, Error: error, Snapshot: this.Snapshot, SessionId: session?.id ?? null })
    this.#connection?.close(error)
    session?.retire(phase === "Terminated" || phase === "StateLost")?.catch(e => this.#report(e))
    if (this.#options.onDisconnected) queueMicrotask(() => this.#observe(this.#options.onDisconnected, info))
  }

  #stopped(c, error) {
    if (this.#connection !== c || this.#state === "Disposed" || this.#state === "Disconnected") return
    if (error instanceof SessionError || error instanceof ProtocolError)
      return this.#disconnect(error)
    if (this.#state === "Connecting") {
      const kind = c.open ? "HandshakeFailed" : "ConnectFailed"
      return this.#disconnect(error instanceof ClientError && error.Kind === "Disconnected"
        ? new ClientError(kind, error.message, error) : error, kind)
    }
    // The retry loop owns a failed candidate. Only an admitted connection starts a loop.
    if (this.#state !== "Connected") return
    if (!this.#session) return this.#disconnect(error)
    this.#until = performance.now() + this.#window
    this.#setState("Reconnecting", "Reconnecting", error)
    this.#scheduleRetry(0)
  }

  #scheduleRetry(attempt) {
    if (this.#state !== "Reconnecting") return
    const left = this.#until - performance.now()
    if (left <= 0) return this.#disconnect(new SessionError("StateLost", "Resume window expired"))
    let delay
    try {
      delay = this.#options.recoveryDelayMs?.(attempt) ?? Math.min(3000, 250 * 2 ** attempt)
      if (!Number.isFinite(delay) || delay < 0) throw new RangeError("Invalid recovery delay")
    } catch (error) { return this.#disconnect(error, "RecoveryFailed") }
    this.#cancelRetry = schedule(async () => {
      if (this.#state !== "Reconnecting") return
      const remaining = this.#until - performance.now()
      if (remaining <= 0) return this.#disconnect(new SessionError("StateLost", "Resume window expired"))
      try { await this.#connect(true, Math.min(this.#options.connectTimeoutMs, remaining)) }
      catch { this.#scheduleRetry(attempt + 1) }
    }, Math.min(delay, left))
  }

  async #establish(c, payload) {
    const r = new Reader(payload, 9)
    const id = r.string(), ticket = r.string()
    r.end()
    check(id.trim() && ticket.trim())
    const previous = this.#session
    const session = new CursorJournal(id, ticket, this.#reliable ? this.#cursors : null, error => {
      if (this.#session === session) this.#disconnect(error)
    })
    await session.load(c.lifetime.signal)
    if (c.closed || c.remoteError || c !== this.#connection) return
    if (previous?.id === id && previous.cursor > session.cursor) session.cursor = previous.cursor
    this.#session = session
    previous?.retire(false)
    this.#phase = "Active"
    // Login waits for session establishment. The ACK response must be free to enter.
    c.call(0, 6, empty, 10000).catch(error => c.close(error))
  }

  #push(c, service, method, payload, metadata) {
    check(c.ready, "Notification before Game hello")
    if (this.#game && service === 0) {
      check(!metadata)
      if (method === 5) return this.#establish(c, payload)
      if (method === 4) {
        const notice = terminationNotice(payload)
        throw new SessionError("Terminated", notice.Message || notice.Reason, notice)
      }
      throw new ProtocolError("Unknown game notification")
    }

    let sequence
    if (this.#game && metadata) {
      check(this.#reliable)
      sequence = sequenceOf(metadata, this.#session)
      if (sequence === null) return
    }
    const route = notifications.get(service + "/" + method)
    const context = Object.freeze({ ServiceId: service, MethodId: method,
      Service: route?.scope ?? null, Method: route?.name ?? null, Sequence: sequence?.toString() ?? null })
    this.#trace?.({ Kind: "Notification", ServiceId: service, MethodId: method, Bytes: payload.length })
    // Unknown routes have no schema. Dispatch diagnostics without guessing a codec.
    const value = route ? this.#options.serializer.decode(payload, {
      ServiceId: service, MethodId: method, Kind: "notification"
    }) : undefined
    if (sequence) this.#session.accept(sequence)
    try {
      const scoped = route && Object.hasOwn(this.#callbacks, route.scope) ? this.#callbacks[route.scope] : null
      const receiver = typeof scoped?.[route?.name] === "function" ? scoped : route?.flat ? this.#callbacks : null
      const handler = receiver?.[route?.name]
      if (typeof handler !== "function" || handler === Object.prototype[route.name]) {
        if (this.#options.onUnhandledNotification) this.#observe(this.#options.onUnhandledNotification, context)
        else this.#report(new Error("Unhandled notification " + service + "/" + method))
        return
      }
      Promise.resolve(handler.call(receiver, value)).catch(error => this.#handlerFailed(context, error))
    } catch (error) { this.#handlerFailed(context, error) }
  }

  #handlerFailed(context, error) {
    if (this.#options.onNotificationError)
      this.#observe(this.#options.onNotificationError, Object.freeze({ ...context, Error: error }))
    else this.#report(error)
  }

  DisposeAsync() {
    if (this.#disposal) return this.#disposal
    // Publish the shared wait before abort listeners can re-enter disposal.
    this.#disposal = Promise.resolve().then(() => this.#cursors?.drain())
    this.#cancelRetry?.()
    this.#setState("Disposed", "SignedOut")
    this.#connection?.close(new ClientError("Disposed"))
    this.#session?.retire(false)
    this.#session = undefined
    this.#termination = this.#failure = null
    return this.#disposal
  }
}

export class RpcClient extends BrowserClient {
  constructor(options, callbacks) { super(false, options, callbacks) }
}

export class LakonaGameClient extends BrowserClient {
  constructor(options, callbacks) { super(true, options, callbacks) }
}
