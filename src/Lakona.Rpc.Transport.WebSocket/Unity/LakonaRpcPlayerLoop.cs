#nullable enable
using Lakona.Rpc.Core;
using UnityEngine;

namespace Lakona.Rpc.Transport.WebSocket
{
    // The clock is independent of Time.timeScale. No callbacks run while the host suspends frames.
    internal sealed class LakonaRpcPlayerLoop : MonoBehaviour
    {
        internal RpcClientScheduler Scheduler { private get; set; } = null!;
        private void Update() => Scheduler.Tick();
    }
}
