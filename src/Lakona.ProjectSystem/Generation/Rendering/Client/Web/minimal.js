import { createClient } from "./lakona-connection.js"

const status = document.querySelector("#status")
let client

async function connect() {
  if (client) return
  status.textContent = "Connecting…"
  const current = client = createClient()
  try {
    await current.ConnectAsync()
    if (client === current) status.textContent = "Connected"
  } catch (error) {
    if (client === current) status.textContent = error.message
  }
}

window.addEventListener("pagehide", () => {
  const previous = client
  client = undefined
  status.textContent = "Disconnected"
  previous?.DisposeAsync().catch(console.warn)
})
window.addEventListener("pageshow", event => { if (event.persisted) void connect() })
void connect()
