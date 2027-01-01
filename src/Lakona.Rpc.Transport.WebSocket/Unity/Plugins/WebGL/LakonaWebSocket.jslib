// Adapted from psygames/UnityWebSocket 2.8.6, Plugins/WebGL/WebSocket.jslib.
// Binary-only bridge with private symbols and deterministic release. MIT, see UnityWebSocket.LICENSE.txt.
var LakonaWebSocketLibrary = {
    $lakonaWebSocketManager: { instances: {} },

    LakonaWebSocketConnect: function(id, urlPtr, maxBytes, onOpen, onMessage, onError) {
        var instances = lakonaWebSocketManager.instances;
        var instance = instances[id] = { ws: null, maxBytes: maxBytes };
        function fail(message) {
            if (instances[id] !== instance) return;
            var length = lengthBytesUTF8(message) + 1;
            var buffer = _malloc(length);
            try {
                stringToUTF8(message, buffer, length);
                {{{ makeDynCall('vii', 'onError') }}}(id, buffer);
            } finally {
                _free(buffer);
            }
        }
        try {
            var ws = instance.ws = new WebSocket(UTF8ToString(urlPtr));
            ws.binaryType = 'arraybuffer';
            ws.onopen = function() {
                if (instances[id] === instance) {{{ makeDynCall('vi', 'onOpen') }}}(id);
            };
            ws.onmessage = function(ev) {
                if (instances[id] !== instance) return;
                var data = ev.data;
                if (ArrayBuffer.isView(data)) data = new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
                else if (data instanceof ArrayBuffer) data = new Uint8Array(data);
                else return fail('Expected a binary WebSocket message.');
                if (!data.length) return;
                if (data.length > maxBytes) return fail('WebSocket message exceeds receive limit.');
                var buffer = _malloc(data.length);
                try {
                    HEAPU8.set(data, buffer);
                    {{{ makeDynCall('viii', 'onMessage') }}}(id, buffer, data.length);
                } finally {
                    _free(buffer);
                }
            };
            ws.onerror = function(ev) {
                fail(ev && (ev.errMsg || ev.message) || 'WebSocket error.');
            };
            ws.onclose = function(ev) {
                fail('WebSocket closed (' + ev.code + ') ' + (ev.reason || ''));
            };
        } catch (error) {
            fail(error.message || 'Unable to create WebSocket.');
        }
    },

    LakonaWebSocketSend: function(id, bufferPtr, offset, length) {
        var instance = lakonaWebSocketManager.instances[id];
        if (!instance || !instance.ws || instance.ws.readyState !== 1) return -1;
        if (instance.ws.bufferedAmount + length > instance.maxBytes) return -2;
        try {
            var start = bufferPtr + offset;
            // The caller can return its rented buffer as soon as this call returns.
            instance.ws.send(HEAPU8.slice(start, start + length).buffer);
            return 0;
        } catch (error) {
            return -3;
        }
    },

    LakonaWebSocketFree: function(id) {
        var instances = lakonaWebSocketManager.instances;
        var instance = instances[id];
        delete instances[id];
        if (!instance || !instance.ws) return;
        var ws = instance.ws;
        ws.onopen = ws.onmessage = ws.onerror = ws.onclose = null;
        if (ws.readyState === 0) {
            // Some adapters reject or ignore close while connecting. This
            // handler owns only the original socket, never a reused managed id.
            ws.onopen = function() {
                ws.onopen = null;
                try { ws.close(1000, 'bye'); } catch (error) {}
            };
        }
        try {
            if (ws.readyState < 2) ws.close(1000, 'bye');
        } catch (error) {
            // Some hosts reject close during the opening handshake.
        }
        if (ws.readyState >= 2) ws.onopen = null;
    }
};
autoAddDeps(LakonaWebSocketLibrary, '$lakonaWebSocketManager');
mergeInto(LibraryManager.library, LakonaWebSocketLibrary);
