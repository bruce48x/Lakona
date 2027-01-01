using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Shared.Contracts.Chat;
using Lakona.Game.Client.Sessions;
using Client.Login;

namespace Client.Chat
{
    public partial class ChatScene : Control
    {
        private readonly CancellationTokenSource _cts = new();
        private LoginClient? _loginClient;
        private ChatClient? _client;
        private LineEdit? _messageField;
        private Button? _sendButton;
        private RichTextLabel? _messageLog;
        private Label? _onlineCount;
        private bool _isSending;
        private readonly ChatHistory _history = new();
        private bool _bound;
        private bool _reading;
        private bool _readFailed;
        private double _untilRead;
        [Export(PropertyHint.Range, "1,60,1")] private double _refreshSeconds = 5;

        public override void _Ready()
        {
            _messageField = GetNode<LineEdit>("%MessageField");
            _sendButton = GetNode<Button>("%SendButton");
            _messageLog = GetNode<RichTextLabel>("%MessageLog");
            _onlineCount = GetNode<Label>("%OnlineCount");

            _messageField.TextSubmitted += _ => OnSendPressed();
            _sendButton.Pressed += OnSendPressed;

            var session = GetNode<ChatSession>("/root/ChatSession");
            if (session.Take() is not { } login)
            {
                AppendSystemMessage("Session expired. Please return to login.");
                SetSendBusy(true);
                return;
            }

            var (loginClient, loginReply) = login;
            _loginClient = loginClient;

            loginClient.OnMessageReceived += ReceiveMessage;
            loginClient.OnUserJoined += UserJoined;
            loginClient.OnUserLeft += UserLeft;
            loginClient.OnDisconnected += Disconnected;

            AppendSystemMessage($"Connected. {loginReply.Members.Count} online.");
            SetOnlineCount(loginReply.Members.Count);

            _history.Merge(loginReply.RecentMessages, AppendMessageText, missing: null);

            SetSendBusy(true);
            _pendingLogin = loginReply;
        }

        private async void OnSendPressed()
        {
            if (!_bound || _isSending || _cts.IsCancellationRequested)
            {
                return;
            }

            if (_loginClient == null || !_loginClient.IsConnected)
            {
                AppendSystemMessage("Not connected.");
                return;
            }

            if (_client == null)
            {
                AppendSystemMessage("Chat not ready.");
                return;
            }

            var text = _messageField?.Text.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            SetSendBusy(true);
            try
            {
                await _client.SendAsync(text);
                if (_cts.IsCancellationRequested) return;
                if (_messageField != null)
                {
                    _messageField.Text = string.Empty;
                }
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested) AppendSystemMessage($"Send status unknown. Checking room history. {ex.Message}");
            }
            finally
            {
                if (!_cts.IsCancellationRequested)
                {
                    _untilRead = 0;
                    SetSendBusy(false);
                }
            }
        }

        private void ReceiveMessage(ChatMessage message) =>
            CallDeferred(nameof(ReceiveDeferred), message.RoomSequence, message.SenderName, message.Text);
        private void UserJoined(ChatMember member) => CallDeferred(nameof(PresenceDeferred), $"{member.Name} joined.");
        private void UserLeft(string name) => CallDeferred(nameof(PresenceDeferred), $"{name} left.");
        private void Disconnected() => CallDeferred(nameof(AppendSystemMessageDeferred), "Disconnected from server.");

        public void ReceiveDeferred(long sequence, string senderName, string text)
        {
            if (_cts.IsCancellationRequested) return;
            if (_history.TryAdvance(sequence)) AppendMessageText(senderName, text);
            else if (sequence > _history.Sequence) _untilRead = 0;
        }

        public void PresenceDeferred(string text)
        {
            if (_cts.IsCancellationRequested) return;
            AppendSystemMessage(text);
            _untilRead = 0;
        }

        public override void _Process(double delta)
        {
            // A rejected final event has no later push to expose the gap.
            if (_cts.IsCancellationRequested || _loginClient == null || _reading) return;
            var phase = _loginClient.GameClient.Snapshot.Phase;
            if (phase is ClientSessionPhase.ConnectionFailed or ClientSessionPhase.Terminated
                or ClientSessionPhase.StateLost or ClientSessionPhase.RefreshRequired)
            {
                GetTree().ChangeSceneToFile("res://Login.tscn");
                return;
            }
            if (!_loginClient.IsConnected || phase != ClientSessionPhase.Active) return;
            _untilRead -= delta;
            if (_untilRead > 0) return;
            _untilRead = Math.Max(1, _refreshSeconds);
            if (_pendingLogin != null && !_binding) _ = BindChatAsync(_pendingLogin);
            else if (_bound && _client != null) _ = RefreshAsync(_client);
        }

        private async Task RefreshAsync(ChatClient client)
        {
            _reading = true;
            try
            {
                var update = await client.ReadAsync(_history.Sequence);
                if (_cts.IsCancellationRequested) return;
                _history.Merge(update.Messages, AppendMessageText, count =>
                    AppendSystemMessage($"{count} earlier messages are no longer available."));
                SetOnlineCount(update.MemberCount);
                _readFailed = false;
            }
            catch (Exception)
            {
                if (_cts.IsCancellationRequested) return;
                if (!_readFailed) AppendSystemMessage("Room history unavailable. Retrying.");
                _readFailed = true;
                _untilRead = Math.Max(1, _refreshSeconds);
            }
            finally { _reading = false; }
        }

        public void AppendSystemMessageDeferred(string text)
        {
            if (!_cts.IsCancellationRequested) AppendSystemMessage(text);
        }

        private void AppendMessageText(string senderName, string text)
        {
            AppendLine($"[{senderName}]: {text}");
        }

        private void AppendSystemMessage(string text)
        {
            AppendLine($"* {text}");
        }

        private void AppendLine(string text)
        {
            _messageLog?.AppendText(text + System.Environment.NewLine);
        }

        private void SetOnlineCount(int count)
        {
            if (_onlineCount != null)
            {
                _onlineCount.Text = $"ONLINE: {count}";
            }
        }

        private void SetSendBusy(bool isBusy)
        {
            _isSending = isBusy;
            if (_sendButton != null)
            {
                _sendButton.Disabled = isBusy;
                _sendButton.Text = isBusy ? "SENDING..." : "SEND";
            }
        }

        private LoginReply? _pendingLogin;
        private bool _binding;

        private async Task BindChatAsync(LoginReply loginReply)
        {
            _binding = true;
            try
            {
                _client ??= new ChatClient(_loginClient!);
                await _client.BindAsync(loginReply);
                if (_cts.IsCancellationRequested) return;
                // Messages may have arrived before this scene subscribed. Merge
                // by room sequence before accepting input, including on reconnect.
                _pendingLogin = null;
                await RefreshAsync(_client);
                if (_cts.IsCancellationRequested) return;
                _bound = true;
                SetSendBusy(false);
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested) AppendSystemMessage($"Chat bind failed: {ex.Message}");
            }
            finally { _binding = false; }
        }

        public override void _ExitTree()
        {
            _cts.Cancel();
            if (_loginClient != null)
            {
                _loginClient.OnMessageReceived -= ReceiveMessage;
                _loginClient.OnUserJoined -= UserJoined;
                _loginClient.OnUserLeft -= UserLeft;
                _loginClient.OnDisconnected -= Disconnected;
            }
            var retiring = _loginClient;
            _loginClient = null;
            _pendingLogin = null;
            _client = null;
            _ = ChatSession.ReleaseAsync(retiring);

            _cts.Dispose();
        }
    }
}
