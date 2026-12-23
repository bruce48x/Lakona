// Little-endian MemoryPack business payloads. The RPC envelope remains big-endian.
const mpNumbers = {
  Boolean: [1, "Uint8"], Char: [2, "Uint16"], Byte: [1, "Uint8"], SByte: [1, "Int8"],
  Int16: [2, "Int16"], UInt16: [2, "Uint16"], Int32: [4, "Int32"], UInt32: [4, "Uint32"],
  Int64: [8, "BigInt64"], UInt64: [8, "BigUint64"], Single: [4, "Float32"], Double: [8, "Float64"]
}
function alignment(type) {
  if (Array.isArray(type)) return type[0] === "nullable" ? alignment(type[1]) : 0
  return type === "Decimal" ? 8 : mpNumbers[type]?.[0] ?? 0
}
function mpType({ServiceId, MethodId, Kind}) {
  const name = ServiceId + "/" + MethodId + "/" + Kind
  const type = mpRoutes.get(name)
  if (type === undefined) throw new ClientError("UnknownContract", name)
  return type
}

class PackBuffer {
  at = 0
  items = 0
  constructor(input) {
    this.read = !!input
    this.set(input ?? new Uint8Array(256))
  }

  set(bytes) {
    this.bytes = bytes
    this.view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength)
  }

  take(size) {
    const start = this.at
    this.at += size
    check(size >= 0 && this.at <= maxFrame, "Invalid MemoryPack length")
    if (this.at > this.bytes.length) {
      check(!this.read, "Truncated MemoryPack payload")
      const buffer = new Uint8Array(Math.min(maxFrame, Math.max(this.at, this.bytes.length * 2)))
      buffer.set(this.bytes)
      this.set(buffer)
    }
    return start
  }

  number(type, value) {
    const [size, format] = mpNumbers[type]
    const start = this.take(size)
    const wide = format.startsWith("Big")
    if (!this.read) {
      if (type === "Boolean") {
        check(typeof value === "boolean")
        value = +value
      } else if (type === "Char") {
        check(typeof value === "string" && value.length === 1)
        value = value.charCodeAt(0)
      } else if (wide) {
        check(typeof value === "string" && /^-?\d+$/.test(value))
        value = BigInt(value)
      } else check(typeof value === "number" && Number.isFinite(value))
      this.view["set" + format](start, value, true)
    }
    const result = this.view["get" + format](start, true)
    if (!this.read && type !== "Single") check(result === value, "Number outside MemoryPack range")
    if (type === "Boolean") { check(result < 2); return !!result }
    if (type === "Char") return String.fromCharCode(result)
    return wide ? String(result) : result
  }

  decimal(value) {
    const at = this.take(16)
    if (!this.read) {
      check(typeof value === "string" && /^-?\d+(\.\d+)?$/.test(value) && value.length <= 60)
      const scale = value.split(".")[1]?.length ?? 0
      const n = BigInt(value.replace(/[-.]/g, ""))
      check(scale <= 28 && n < (1n << 96n), "Invalid decimal")
      this.view.setUint32(at, (scale << 16) | (value.startsWith("-") ? 0x80000000 : 0), true)
      this.view.setUint32(at + 4, Number(n >> 64n), true)
      this.view.setBigUint64(at + 8, n, true)
      return
    }
    const flags = this.view.getUint32(at, true)
    const scale = (flags >>> 16) & 255
    check(!(flags & 0x7f00ffff) && scale <= 28)
    const n = (BigInt(this.view.getUint32(at + 4, true)) << 64n) | this.view.getBigUint64(at + 8, true)
    const s = String(n).padStart(scale + 1, "0")
    return (flags >>> 31 ? "-" : "") + (scale ? s.slice(0, -scale) + "." + s.slice(-scale) : s)
  }

  string(value, binary) {
    if (!this.read) {
      if (value == null) return this.number("Int32", -1)
      check(typeof value === "string")
      const data = binary ? Uint8Array.from(atob(value), c => c.charCodeAt(0)) : utf8.encode(value)
      const utf = !binary && data.length > 0
      this.number("Int32", utf ? ~data.length : data.length)
      if (utf) this.number("Int32", value.length)
      const at = this.take(data.length)
      this.bytes.set(data, at)
      return
    }
    const n = this.number("Int32")
    if (n === -1) return null
    if (n < 0) {
      check(!binary)
      const chars = this.number("Int32")
      const value = decoder.decode(this.bytes.subarray(this.take(~n), this.at))
      check(chars === value.length || chars === -1)
      return value
    }
    const data = this.bytes.subarray(this.take(binary ? n : 2 * n), this.at)
    if (!binary) return new TextDecoder("utf-16le", {fatal:true, ignoreBOM:true}).decode(data)
    let s = ""
    for (let i = 0; i < n; i += 16384) s += String.fromCharCode(...data.subarray(i, i + 16384))
    return btoa(s)
  }

  length(size) {
    if (!this.read && size >= 128) {
      const short = size <= 32767
      this.number("Byte", short ? 132 : 130)
      return this.number(short ? "Int16" : "Int32", size)
    }
    const tag = this.number("Byte", size)
    if (tag < 128) return tag
    check(tag === 132 || tag === 130, "Invalid member size")
    const result = this.number(tag === 132 ? "Int16" : "Int32")
    check(result >= 0)
    return result
  }

  object(type, value, depth) {
    const [versioned, fields] = mpObjects.get(type)
    const count = this.number("Byte", value == null ? 255 : fields.length)
    if (count === 255) return null
    check(count < 250 && (versioned || count <= fields.length))
    const result = {}
    const start = this.at
    const sizes = []
    if (versioned && this.read) for (let i = 0; i < count; i++) sizes.push(this.length())
    for (let i = 0; i < count; i++) {
      const field = fields[i]
      const at = this.at
      if (this.read && versioned && sizes[i] === 0) continue
      if (!field) {
        if (this.read) this.take(sizes[i])
      } else {
        const [key, shape] = field
        if (this.read) {
          const item = this.value(shape, undefined, depth)
          Object.defineProperty(result, key, {value:item, enumerable:true, writable:true, configurable:true})
          if (versioned) check(this.at - at === sizes[i], "Invalid member length")
        } else if (Object.hasOwn(value, key) && value[key] !== undefined) this.value(shape, value[key], depth)
        else check(versioned, "Missing MemoryPack member " + key)
      }
      if (versioned && !this.read) sizes.push(this.at - at)
    }
    if (versioned && !this.read) {
      const header = sizes.reduce((n, size) => n + (size < 128 ? 1 : size <= 32767 ? 3 : 5), 0)
      const end = this.take(header)
      this.bytes.copyWithin(start + header, start, end)
      this.at = start
      for (const size of sizes) this.length(size)
      this.at = end + header
    }
    return result
  }

  collection([kind, item, mapped], value, depth) {
    const map = kind === "map"
    if (!this.read && value != null) check(map ? typeof value === "object" && !Array.isArray(value) : Array.isArray(value))
    const entries = !this.read && value != null && map ? Object.entries(value) : value
    const count = this.number("Int32", entries?.length ?? -1)
    if (count === -1) return null
    check(count >= 0 && (this.items += count) <= 1000000)
    const result = map ? {} : []
    const keyAlign = alignment(item), valueAlign = alignment(mapped)
    const packed = map && keyAlign && valueAlign
    for (let i = 0; i < count; i++) {
      if (!map) {
        const entry = this.value(item, entries?.[i], depth)
        if (this.read) result.push(entry)
        continue
      }
      // Unmanaged KeyValuePair uses the CLR's field and trailing padding.
      const begin = this.at
      const pad = n => this.take((n - (this.at - begin) % n) % n)
      const key = entries?.[i][0]
      const name = this.value(item, item === "String" || keyAlign === 8 ? key : Number(key), depth)
      if (packed) pad(valueAlign)
      const entry = this.value(mapped, entries?.[i][1], depth)
      if (packed) pad(Math.max(keyAlign, valueAlign))
      if (this.read) Object.defineProperty(result, name, {value:entry, enumerable:true, writable:true, configurable:true})
    }
    return result
  }

  value(type, value, depth = 0) {
    check(depth < 100, "MemoryPack depth limit")
    if (typeof type === "number") return this.object(type, value, depth + 1)
    if (type === "String" || type === "bytes") return this.string(value, type === "bytes")
    if (type === "Decimal") return this.decimal(value)
    if (!Array.isArray(type)) return this.number(type, value)
    if (type[0] !== "nullable") return this.collection(type, value, depth + 1)
    const align = alignment(type[1])
    check(align > 0)
    const present = this.number("Boolean", value != null)
    this.take(align - 1)
    if (present) return this.value(type[1], value, depth + 1)
    this.take(type[1] === "Decimal" ? 16 : align)
    return null
  }
}

export const memoryPackSerializer = Object.freeze({
  encode(value, context) {
    const buffer = new PackBuffer()
    buffer.value(mpType(context), value)
    return buffer.bytes.subarray(0, buffer.at)
  },
  decode(bytes, context) {
    const buffer = new PackBuffer(bytes)
    const result = buffer.value(mpType(context))
    check(buffer.at === bytes.length, "Trailing MemoryPack bytes")
    return result
  }
})
