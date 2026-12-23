export type ConnectionState = "Created" | "Connecting" | "Connected" | "Reconnecting" | "Disconnected" | "Disposed"
export type ClientSessionPhase = "SignedOut" | "Connecting" | "Ready" | "Active" | "Reconnecting" | "RefreshRequired" | "StateLost" | "Terminated" | "ConnectionFailed"
export interface SessionTerminationNotice {
  readonly Reason: "ReplacedByNewLogin" | "ServerShutdown" | "Maintenance" | "Unauthorized" | "Policy" | "StateLost" | "Application"
  readonly Message: string | null
  readonly IssuedAt: string | null
  readonly IssuedAtTicks: string | null
}
export interface ClientConnectionFailure {
  readonly Kind: string
  readonly Message: string
}
export interface ClientSessionSnapshot {
  readonly Phase: ClientSessionPhase
  readonly SessionId: string | null
  readonly LastReliableSequence: string
  readonly Termination: SessionTerminationNotice | null
  readonly Failure: ClientConnectionFailure | null
}
export interface NotificationContext {
  readonly ServiceId: number
  readonly MethodId: number
  readonly Service: string | null
  readonly Method: string | null
  readonly Sequence: string | null
}
export interface NotificationFailure extends NotificationContext {
  readonly Error: unknown
}
export interface DisconnectInfo {
  readonly Kind: string
  readonly Error: unknown
  readonly SessionId: string | null
  readonly Snapshot: ClientSessionSnapshot
}
export interface CursorStore {
  load(sessionId: string, signal: AbortSignal): string | null | undefined | Promise<string | null | undefined>
  save(sessionId: string, sequence: string, signal: AbortSignal): void | Promise<void>
  clear?(sessionId: string): void | Promise<void>
}
export interface CallOptions {
  timeoutMs?: number
  signal?: AbortSignal
}
/** Augment this interface with wire types for Shared's custom JSON converters. */
export interface CustomJsonTypes {}
export type WireValue<K extends string> = K extends keyof CustomJsonTypes ? CustomJsonTypes[K] : unknown
export interface PayloadContext {
  readonly ServiceId: number
  readonly MethodId: number
  readonly Kind: "request" | "response" | "notification"
}
export interface RpcSerializer {
  encode(value: unknown, context: PayloadContext): Uint8Array
  decode(bytes: Uint8Array, context: PayloadContext): unknown
}
export const jsonSerializer: RpcSerializer
export interface FrameCodec {
  encode(frame: Uint8Array): Uint8Array
  decode(frame: Uint8Array): Uint8Array
}
export type WebSocketLike = Pick<WebSocket, "onopen" | "onerror" | "onmessage" | "onclose" |
  "close" | "send" | "binaryType" | "bufferedAmount" | "readyState">
export type RpcDiagnostic =
  | { Kind: "Sent" | "Received", Bytes: number, FrameType: number }
  | { Kind: "State", State: ConnectionState }
  | { Kind: "Notification", Bytes: number, ServiceId: number, MethodId: number }
  | { Kind: "Call", ServiceId: number, MethodId: number, RequestId: number, Status?: number,
      Outcome: "Response" | "RpcError" | "Canceled" | "Timeout" | "Failed", DurationMs: number, Pending: number }
export interface RpcClientOptions {
  serializer?: RpcSerializer
  frameCodec?: FrameCodec
  webSocketFactory?(url: string): WebSocketLike
  keepAlive?: { intervalMs: number, timeoutMs: number }
  onDiagnostic?(event: Readonly<RpcDiagnostic>): void
  url: string
  connectTimeoutMs?: number
  requestTimeoutMs?: number
  onStateChanged?(state: ConnectionState, error?: Error): void
  onDisconnected?(info: DisconnectInfo): void
  onUnhandledNotification?(context: NotificationContext): void
  onNotificationError?(context: NotificationFailure): void
  onError?(error: unknown): void
}
export interface GameClientOptions extends RpcClientOptions {
  recoveryDelayMs?(attempt: number): number
  cursorStore?: CursorStore
}
export class RpcClient {
  constructor(options: RpcClientOptions, callbacks?: Callbacks)
  readonly Api: RpcApi
  readonly ConnectionState: ConnectionState
  readonly IsConnected: boolean
  ConnectAsync(options?: CallOptions): Promise<void>
  DisposeAsync(): Promise<void>
}
export class ClientError extends Error {
  constructor(kind: string, message?: string, cause?: unknown)
  readonly Kind: string
  readonly CloseCode?: number
  readonly Termination?: SessionTerminationNotice | null
}
export class RpcError extends Error {
  constructor(status: number, message?: string)
  readonly status: number
}
export class LakonaGameClient {
  constructor(options: GameClientOptions, callbacks?: Callbacks)
  readonly Api: RpcApi
  readonly ConnectionState: ConnectionState
  readonly IsConnected: boolean
  readonly Snapshot: ClientSessionSnapshot
  readonly ReliablePushEnabled: boolean
  readonly ReliablePushAckRequired: false
  /** Server resume window in milliseconds. */
  readonly SessionResumeWindow: number
  ConnectAsync(options?: CallOptions): Promise<void>
  DisposeAsync(): Promise<void>
}
