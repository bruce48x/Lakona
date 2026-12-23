import { LakonaGameClient } from "./lakona.js"

const canvas = document.querySelector("canvas")
const ctx = canvas.getContext("2d")
const form = document.querySelector("form")
const status = document.querySelector("#status")
const score = document.querySelector("#score")
const error = document.querySelector("[role=alert]")
const keys = new Set()
const url = "ws://127.0.0.1:20000/ws"
let client, playerId, tick, lastInput, sending

function draw(world) {
  ctx.fillStyle = "#0b192e"
  ctx.fillRect(0, 0, canvas.width, canvas.height)
  ctx.fillStyle = "#294465"
  for (let x = 0; x < canvas.width; x += 40)
    for (let y = 0; y < canvas.height; y += 40) ctx.fillRect(x, y, 2, 2)
  if (!world) return
  function body(entity, radius, color) {
    const x = canvas.width * entity.X / world.Width
    const y = canvas.height * (1 - entity.Y / world.Height)
    ctx.beginPath()
    ctx.arc(x, y, radius, 0, Math.PI * 2)
    ctx.fillStyle = color
    ctx.fill()
    if (entity.MaxHealth) {
      ctx.fillStyle = "#35435b"
      ctx.fillRect(x - 18, y - 26, 36, 4)
      ctx.fillStyle = color
      ctx.fillRect(x - 18, y - 26, 36 * entity.Health / entity.MaxHealth, 4)
    }
    return { x, y }
  }
  for (const monster of world.Monsters) body(monster, 12, "#ff7182")
  for (const bullet of world.Bullets) body(bullet, 4, "#ffe486")
  for (const player of world.Players) {
    const local = player.PlayerId === playerId
    if (local) score.textContent = player.IsAlive
      ? "HP " + player.Health + "   /   Score " + player.Score
      : "Respawn in " + Math.ceil(player.RespawnSeconds) + "s"
    if (!player.IsAlive) continue
    const { x, y } = body(player, 15, local ? "#58edc4" : "#82b9ff")
    ctx.fillStyle = "white"
    ctx.textAlign = "center"
    ctx.font = "bold 16px system-ui"
    ctx.fillText(player.Name, x, y + 36)
  }
}
draw()

function OnWorldUpdated(world) {
  if (tick !== undefined && BigInt(world.Tick) < tick) return
  tick = BigInt(world.Tick)
  draw(world)
}

form.onsubmit = async event => {
  event.preventDefault()
  form.querySelector("button").disabled = true
  error.textContent = ""
  tick = playerId = lastInput = undefined
  const current = client = new LakonaGameClient({
    url,
    onStateChanged(state, reason) {
      if (client !== current) return
      status.textContent = state
      if (state !== "Connected") {
        keys.clear()
        lastInput = undefined
      }
      if (state === "Disconnected") {
        form.hidden = false
        error.textContent = reason?.message ?? state
      }
    }
  }, { OnWorldUpdated })
  try {
    await current.ConnectAsync()
    const reply = await current.Api.Shared.Game.LoginAsync({ PlayerName: form.querySelector("input").value })
    if (!reply.Success) throw new Error(reply.Error)
    playerId = reply.PlayerId
    form.hidden = true
    OnWorldUpdated(reply.World)
  } catch (e) {
    error.textContent = e.message
    await current.DisposeAsync()
  } finally { form.querySelector("button").disabled = false }
}

addEventListener("keydown", event => {
  if (!form.hidden) return
  if (event.code.startsWith("Arrow")) event.preventDefault()
  keys.add(event.code)
})
addEventListener("keyup", event => keys.delete(event.code))
addEventListener("blur", () => keys.clear())
addEventListener("pagehide", () => client?.DisposeAsync())
const down = (key, arrow) => Number(keys.has(key) || keys.has(arrow))

setInterval(async () => {
  if (!form.hidden || !client.IsConnected || sending) return
  const DirectionX = down("KeyD", "ArrowRight") - down("KeyA", "ArrowLeft")
  const DirectionY = down("KeyW", "ArrowUp") - down("KeyS", "ArrowDown")
  const direction = DirectionX + "/" + DirectionY
  if (lastInput === direction) return
  sending = true
  lastInput = direction
  try {
    await client.Api.Shared.Game.SubmitInputAsync({ DirectionX, DirectionY })
  } catch (e) {
    lastInput = undefined
    console.warn(e)
  } finally { sending = false }
}, 50)
