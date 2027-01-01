using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Shared.Contracts.Chat;
using Client.Chat;
using Lakona.Game.Client;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.WebSocket;

namespace Client.Login
{
    public partial class LoginScene : Control
    {
        [Export] private string _serverHost = "127.0.0.1";
        [Export] private int _serverPort = 20000;
        [Export] private string _serverPath = "/ws";

        private readonly CancellationTokenSource _cts = new();
        private LineEdit? _nameField;
        private Button? _connectButton;
        private Label? _statusLabel;
        private bool _isConnecting;
        private LoginClient? _pending;
        private bool _exiting;

        public override void _Ready()
        {
            _nameField = GetNode<LineEdit>("%NameField");
            _nameField.TextSubmitted += _ => OnConnectPressed();

            _connectButton = GetNode<Button>("%ConnectButton");
            _connectButton.Pressed += OnConnectPressed;

            _statusLabel = GetNode<Label>("%StatusLabel");

            SetBusy(false);
        }

        private async void OnConnectPressed()
        {
            if (_exiting || _isConnecting)
            {
                return;
            }

            var name = _nameField?.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                SetStatus("Enter a name.");
                _nameField?.GrabFocus();
                return;
            }

            SetBusy(true);
            SetStatus("Connecting...");

            try
            {
                var client = _pending = new LoginClient(CreateLakonaGameClientOptions());
                await client.ConnectAsync(_cts.Token);
                if (_exiting) return;
                var reply = await client.LoginAsync(name);
                if (_exiting) return;
                var session = GetNode<ChatSession>("/root/ChatSession");
                session.Offer(client, reply);
                _pending = null;
                try
                {
                    var result = GetTree().ChangeSceneToFile("res://Chat.tscn");
                    if (result != Error.Ok) throw new InvalidOperationException($"Cannot open chat: {result}");
                }
                catch
                {
                    session.Withdraw(client);
                    throw;
                }
            }
            catch (Exception ex)
            {
                if (_exiting) return;
                SetStatus($"Connection failed: {ex.Message}");
                await ChatSession.ReleaseAsync(TakePending());
            }
            finally
            {
                if (!_exiting) SetBusy(false);
            }
        }

        private LoginClient? TakePending()
        {
            var client = _pending;
            _pending = null;
            return client;
        }

        private void SetStatus(string text)
        {
            if (_statusLabel != null)
            {
                _statusLabel.Text = text;
            }
        }

        private void SetBusy(bool isBusy)
        {
            _isConnecting = isBusy;
            if (_connectButton != null)
            {
                _connectButton.Disabled = isBusy;
                _connectButton.Text = isBusy ? "CONNECTING..." : "CONNECT";
            }
        }

        private LakonaGameClientOptions CreateLakonaGameClientOptions()
        {
            var endpoint = $"ws://{_serverHost}:{_serverPort}{NormalizePath(_serverPath)}";
            return new LakonaGameClientOptions(
                () => new WsTransport(endpoint),
                new MemoryPackRpcSerializer())
                .UseSecurity(ConfigureTransportSecurity);
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            return path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
        }

        private static void ConfigureTransportSecurity(TransportSecurityConfig security)
        {
            security.EnableCompression = false;
            security.CompressionThresholdBytes = 1024;
            security.EnableEncryption = false;
            security.EncryptionKeyBase64 = null;
        }

        public override void _ExitTree()
        {
            _exiting = true;
            var client = TakePending();
            try { _cts.Cancel(); }
            finally
            {
                _ = ChatSession.ReleaseAsync(client);
                _cts.Dispose();
            }
        }
    }
}
