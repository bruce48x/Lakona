// UnityWebSocket 2.8.6 WebGL manager, adapted for Lakona. See UnityWebSocket.LICENSE.txt.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AOT;
using Lakona.Rpc.Core;
using UnityEngine;
using UnityEngine.Scripting;

[assembly: AlwaysLinkAssembly]

namespace Lakona.Rpc.Transport.WebSocket
{
    internal sealed class UnityWebSocket : UnityWsClient, IRpcScheduledTransport
    {
        private static readonly Dictionary<int, UnityWebSocket> Sockets = new Dictionary<int, UnityWebSocket>();
        private static int _lastId;
        private int _id;

        private UnityWebSocket(Uri uri, RpcClientScheduler scheduler) : base(uri, scheduler.Context!) => Scheduler = scheduler;
        public RpcClientScheduler Scheduler { get; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            var player = SynchronizationContext.Current ??
                throw new InvalidOperationException("Unity WebSocket requires a player synchronization context.");
            var scheduler = new RpcClientScheduler(player);
            var driver = new GameObject("Lakona RPC");
            UnityEngine.Object.DontDestroyOnLoad(driver);
            driver.AddComponent<LakonaRpcPlayerLoop>().Scheduler = scheduler;
            WsTransport.RegisterUnityClient(uri => new UnityWebSocket(uri, scheduler));
        }

        private delegate void OpenCallback(int id);
        private delegate void MessageCallback(int id, IntPtr data, int count);
        private delegate void ErrorCallback(int id, IntPtr error);

        [DllImport("__Internal")]
        private static extern void LakonaWebSocketConnect(int id, string url, int maxBytes,
            OpenCallback open, MessageCallback message, ErrorCallback error);

        [DllImport("__Internal")]
        private static extern int LakonaWebSocketSend(int id, byte[] data, int offset, int count);

        [DllImport("__Internal")]
        private static extern void LakonaWebSocketFree(int id);

        protected override void OpenSocket(string url)
        {
            _id = checked(++_lastId);
            Sockets.Add(_id, this);
            LakonaWebSocketConnect(_id, url, RpcProtocolLimits.DefaultMaxLengthPrefixedFrameSize,
                Opened, Message, Closed);
        }

        protected override void SendBinary(byte[] buffer, int offset, int count)
        {
            if (LakonaWebSocketSend(_id, buffer, offset, count) != 0)
                throw new IOException("Unity WebSocket rejected the binary send.");
        }

        protected override void ReleaseSocket()
        {
            // Remove before calling JS. A synchronous close or a late event must
            // never complete an operation on a different connection generation.
            if (Sockets.Remove(_id)) LakonaWebSocketFree(_id);
        }

        [MonoPInvokeCallback(typeof(OpenCallback))]
        private static void Opened(int id)
        {
            if (Sockets.TryGetValue(id, out var socket)) socket.OnOpen();
        }

        [MonoPInvokeCallback(typeof(MessageCallback))]
        private static void Message(int id, IntPtr data, int count)
        {
            if (!Sockets.TryGetValue(id, out var socket)) return;
            var bytes = new byte[count];
            Marshal.Copy(data, bytes, 0, count);
            socket.OnBinary(bytes);
        }

        [MonoPInvokeCallback(typeof(ErrorCallback))]
        private static void Closed(int id, IntPtr error)
        {
            if (Sockets.TryGetValue(id, out var socket))
                socket.Stop(new IOException(Marshal.PtrToStringAnsi(error) ?? "WebSocket closed."));
        }
    }
}
