using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class GodotClientCodeTemplates
{
    public static string RenderGameClient()
    {
        return """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Client.Generated;
        using Lakona.Game.Client;
        using Shared.Contracts.Game;

        namespace Client.Game;

        public sealed class GameClient : IGameCallback, IAsyncDisposable
        {
            private readonly LakonaGameClient _client;
            // Full snapshots are replaceable; retain only the newest one awaiting the scene thread.
            private WorldSnapshot? _latestSnapshot;
            private int _disconnected;

            public GameClient(LakonaGameClientOptions options)
            {
                _client = new LakonaGameClient(options, this);
                _client.Disconnected += _ => Interlocked.Exchange(ref _disconnected, 1);
            }

            public async Task ConnectAsync(CancellationToken cancellationToken) => await _client.ConnectAsync(cancellationToken);

            public async Task<LoginReply> LoginAsync(string playerName) =>
                await _client.Api.Shared.Game.LoginAsync(new LoginRequest { PlayerName = playerName });

            public ValueTask SubmitInputAsync(float x, float y) =>
                _client.Api.Shared.Game.SubmitInputAsync(new PlayerInput { DirectionX = x, DirectionY = y });

            public bool TryConsumeLatestSnapshot(out WorldSnapshot snapshot)
            {
                var latest = Interlocked.Exchange(ref _latestSnapshot, null);
                if (latest is null)
                {
                    snapshot = null!;
                    return false;
                }

                snapshot = latest;
                return true;
            }
            public bool ConsumeDisconnected() => Interlocked.Exchange(ref _disconnected, 0) != 0;
            public ValueTask DisposeAsync() => _client.DisposeAsync();

            void IGameCallback.OnWorldUpdated(WorldSnapshot snapshot) => Interlocked.Exchange(ref _latestSnapshot, snapshot);
        }
        """;
    }

    public static string RenderGameScene(LakonaProjectSpec spec)
    {
        var transportUsing = RenderTransportUsing(spec.Transport);
        var serializerUsing = RenderSerializerUsing(spec.Serializer);
        var transportExpression = RenderTransportExpression(spec.Transport);
        var serializerExpression = RenderSerializerExpression(spec.Serializer);
        var pathField = spec.Transport == TransportKind.WebSocket
            ? """[Export] private string _serverPath = "/ws";"""
            : string.Empty;

        return $$"""
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Godot;
        using Lakona.Game.Client;
        using Lakona.Rpc.Client;
        using Lakona.Rpc.Core;
        using Microsoft.Extensions.Logging;
        using Shared.Contracts.Game;
        {{serializerUsing}}
        {{transportUsing}}

        namespace Client.Game;

        public partial class GameScene : Control
        {
            // Replace this provider to use Serilog, a game-engine logger, or another project-specific logger.
            private static readonly ILoggerFactory ClientLoggerFactory = LoggerFactory.Create(static logging =>
            {
                logging.AddSimpleConsole(options =>
                {
                    options.SingleLine = true;
                    options.TimestampFormat = "HH:mm:ss ";
                });
                logging.SetMinimumLevel(LogLevel.Information);
            });

            [Export] private string _serverHost = "127.0.0.1";
            [Export] private int _serverPort = {{spec.ServerPort}};
            {{pathField}}

            private LineEdit _nameField = null!;
            private Button _connectButton = null!;
            private Label _statusLabel = null!;
            private Control _loginPanel = null!;
            private Control _hud = null!;
            private ColorRect _playerColor = null!;
            private Label _playerLabel = null!;
            private Label _scoreLabel = null!;
            private Label _healthLabel = null!;
            private ProgressBar _healthBar = null!;
            private CancellationTokenSource? _cts;
            private GameClient? _client;
            private WorldSnapshot? _world;
            private long _localPlayerId;
            private bool _loginPending;
            private bool _exiting;
            private bool _inputPending;
            private double _inputAccumulator;
            private readonly List<HitEffect> _hitEffects = new();
            private const double HitEffectDuration = 0.22;

            public override void _Ready()
            {
                _nameField = GetNode<LineEdit>("Ui/LoginPanel/VBox/Action/Name");
                _connectButton = GetNode<Button>("Ui/LoginPanel/VBox/Action/Play");
                _statusLabel = GetNode<Label>("Ui/LoginPanel/VBox/Status");
                _loginPanel = GetNode<Control>("Ui/LoginPanel");
                _hud = GetNode<Control>("Ui/Hud");
                _playerColor = GetNode<ColorRect>("Ui/Hud/HBox/Marker");
                _playerLabel = GetNode<Label>("Ui/Hud/HBox/Player");
                _scoreLabel = GetNode<Label>("Ui/Hud/HBox/Score");
                _healthLabel = GetNode<Label>("Ui/Hud/HBox/Health");
                _healthBar = GetNode<ProgressBar>("Ui/Hud/HBox/HealthBar");
                _connectButton.Pressed += OnConnectPressed;
                _nameField.TextSubmitted += _ => OnConnectPressed();
                Resized += LayoutArena;
                LayoutArena();
                ShowLogin(string.Empty);
                if (IsHeadlessSmokeEnabled()) _ = RunHeadlessSmokeAsync();
            }

            private void LayoutArena()
            {
                _loginPanel.Size = new Vector2(MathF.Min(316f, Size.X * 0.84f), _loginPanel.Size.Y);
                _playerLabel.Visible = Size.X >= 480f;
                QueueRedraw();
            }

            public override void _Process(double delta)
            {
                if (_exiting) return;
                if (_client is null || _loginPending) return;
                if (_client.TryConsumeLatestSnapshot(out var snapshot)) ApplyWorldSnapshot(snapshot);
                if (_client.ConsumeDisconnected())
                {
                    ShowLogin("Disconnected. Re-enter your name to reconnect.");
                    _ = DisposeClientAsync();
                    return;
                }

                var now = Time.GetTicksMsec() / 1000.0;
                var hadHitEffects = _hitEffects.Count > 0;
                _hitEffects.RemoveAll(effect => effect.ExpiresAt <= now);
                if (hadHitEffects) QueueRedraw();
                _inputAccumulator += delta;
                if (_localPlayerId == 0 || _inputAccumulator < 0.05 || _inputPending) return;
                _inputAccumulator = 0;
                var direction = Vector2.Zero;
                if (Input.IsKeyPressed(Key.A)) direction.X -= 1f;
                if (Input.IsKeyPressed(Key.D)) direction.X += 1f;
                if (Input.IsKeyPressed(Key.W)) direction.Y += 1f;
                if (Input.IsKeyPressed(Key.S)) direction.Y -= 1f;
                if (direction.LengthSquared() > 1f) direction = direction.Normalized();
                _ = SendInputAsync(direction);
            }

            public override void _Draw()
            {
                var size = GetViewportRect().Size;
                var top = _hud.Visible ? _hud.Size.Y : 0f;
                if (size.X < 1f || size.Y <= top + 1f) return;
                var arena = new Rect2(0, top, size.X, size.Y - top);
                DrawArenaBackdrop(arena);
                if (_world is null || _localPlayerId == 0)
                {
                    DrawDemoBattle(arena);
                    return;
                }

                foreach (var bullet in _world.Bullets)
                {
                    var point = WorldToScreen(arena, bullet.X, bullet.Y);
                    var direction = new Vector2(bullet.DirectionX, -bullet.DirectionY);
                    if (direction.LengthSquared() < 0.001f) direction = Vector2.Right;
                    direction = direction.Normalized();
                    DrawLine(point - direction * 12f, point + direction * 4f, new Color("59f6c5"), 3f, antialiased: true);
                }
                foreach (var monster in _world.Monsters)
                {
                    var point = WorldToScreen(arena, monster.X, monster.Y);
                    DrawAgent(point, new Color("ff4c40"), Vector2.Left, 12f);
                    DrawSegmentedHealth(point + new Vector2(0f, -23f), 36f, monster.Health, monster.MaxHealth, new Color("ff4c40"));
                }
                foreach (var player in _world.Players)
                {
                    var point = WorldToScreen(arena, player.X, player.Y);
                    var color = PlayerColor(player.PlayerId);
                    var direction = new Vector2(player.DirectionX, -player.DirectionY);
                    if (player.PlayerId == _localPlayerId) DrawArc(point, 25f, 0f, MathF.Tau, 40, new Color("59f6c5"), 3f, antialiased: true);
                    DrawAgent(point, player.IsAlive ? color : new Color(color, 0.35f), direction, player.IsAlive ? 14f : 9f);
                    if (player.PlayerId != _localPlayerId) DrawSegmentedHealth(point + new Vector2(0f, -26f), 42f, player.Health, player.MaxHealth, color);
                }

                var now = Time.GetTicksMsec() / 1000.0;
                foreach (var effect in _hitEffects)
                {
                    var remaining = effect.ExpiresAt - now;
                    var progress = 1.0 - remaining / HitEffectDuration;
                    var alpha = (float)Math.Clamp(remaining / HitEffectDuration, 0.0, 1.0);
                    DrawArc(WorldToScreen(arena, effect.X, effect.Y), (float)(16.0 + 14.0 * progress), 0f, MathF.Tau, 40, new Color(1f, 0.8f, 0.12f, alpha), 3f, antialiased: true);
                }
            }

            private void DrawArenaBackdrop(Rect2 arena)
            {
                DrawRect(arena, new Color("0a121d"));
                if (_world is null || _localPlayerId == 0) return;
                // Ground markings share the entity transform, including camera clamping.
                var origin = WorldToScreen(arena, 0f, 0f);
                var unit = WorldToScreen(arena, 1f, 0f);
                var spacing = unit.X - origin.X;
                var center = WorldToScreen(arena, _world.Width * 0.5f, _world.Height * 0.5f);
                var radius = MathF.Min(_world.Width, _world.Height) * spacing * 0.43f;
                var firstX = arena.Position.X + ((origin.X - arena.Position.X) % spacing + spacing) % spacing;
                var firstY = arena.Position.Y + ((origin.Y - arena.Position.Y) % spacing + spacing) % spacing;
                for (var x = firstX; x < arena.End.X; x += spacing) DrawLine(new Vector2(x, arena.Position.Y), new Vector2(x, arena.End.Y), new Color(1f, 1f, 1f, 0.035f));
                for (var y = firstY; y < arena.End.Y; y += spacing) DrawLine(new Vector2(arena.Position.X, y), new Vector2(arena.End.X, y), new Color(1f, 1f, 1f, 0.035f));
                DrawArc(center, radius, 0f, MathF.Tau, 96, new Color(1f, 1f, 1f, 0.13f), 8f, antialiased: true);
                DrawArc(center, radius * 0.58f, 0f, MathF.Tau, 72, new Color(1f, 1f, 1f, 0.1f), 4f, antialiased: true);
                DrawLine(new Vector2(center.X, center.Y - radius), new Vector2(center.X, center.Y - radius * 0.72f), new Color(1f, 1f, 1f, 0.16f), 4f);
                DrawLine(new Vector2(center.X, center.Y + radius * 0.72f), new Vector2(center.X, center.Y + radius), new Color(1f, 1f, 1f, 0.16f), 4f);
                DrawLine(new Vector2(center.X - radius, center.Y), new Vector2(center.X - radius * 0.72f, center.Y), new Color(1f, 1f, 1f, 0.16f), 4f);
                DrawLine(new Vector2(center.X + radius * 0.72f, center.Y), new Vector2(center.X + radius, center.Y), new Color(1f, 1f, 1f, 0.16f), 4f);
            }

            private void DrawDemoBattle(Rect2 arena)
            {
                var width = arena.Size.X;
                var height = arena.Size.Y;
                var mint = new Color(0.35f, 0.965f, 0.77f);
                var coral = new Color(1f, 0.37f, 0.32f);
                var grid = new Color(0.47f, 0.74f, 1f, 0.07f);
                for (var x = 0f; x < width; x += 40f) DrawLine(new Vector2(x, 0), new Vector2(x, height), grid, 1f, antialiased: true);
                for (var y = 0f; y < height; y += 40f) DrawLine(new Vector2(0, y), new Vector2(width, y), grid, 1f, antialiased: true);
                if (width < 680f) return;
                var center = new Vector2(width * 0.755f, height * 0.49f);
                var radius = MathF.Min(width * 0.212f, height * 0.39f);
                var scale = radius / 170f;
                for (var i = 1; i <= 4; i++)
                {
                    var ring = radius * i / 4f;
                    DrawCircle(center, ring, new Color(0.1f, 0.65f, 0.7f, 0.036f), antialiased: true);
                    DrawArc(center, ring, 0f, MathF.Tau, 96, new Color(0.35f, 0.965f, 0.77f, 0.13f), 1f, antialiased: true);
                }
                for (var i = 0; i < 60; i++)
                {
                    var angle = i * MathF.PI / 30f;
                    var axis = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    DrawLine(center + axis * radius, center + axis * (radius + (i % 5 == 0 ? 9 : 3)), new Color(0.4f, 0.86f, 0.84f, 0.42f), 2f, antialiased: true);
                }
                var aim = new Vector2(0.8f, -0.6f);
                var hero = center - aim * (radius * 0.25f);
                var enemy = center + aim * (radius * 0.78f);
                DrawCircle(hero, 40f * scale, new Color(0.35f, 0.965f, 0.77f, 0.1f), antialiased: true);
                DrawAgent(hero, mint, aim, 24f * scale);
                DrawAgent(enemy, coral, -aim, 15f * scale);
                DrawAgent(center + new Vector2(-0.68f, -0.44f) * radius, coral, new Vector2(1, 1), 11f * scale);
                DrawAgent(center + new Vector2(0.55f, 0.57f) * radius, coral, new Vector2(-1, -0.55f), 12f * scale);
                for (var i = 0; i < 3; i++)
                {
                    var trail = hero + aim * ((61f + 24f * i) * scale);
                    DrawLine(trail, trail + aim * 12f * scale, mint, 4f, antialiased: true);
                }
                DrawSegmentedHealth(enemy - new Vector2(0f, 30f * scale), 42f * scale, 3, 5, coral);
            }

            private void DrawAgent(Vector2 point, Color color, Vector2 direction, float radius)
            {
                DrawArc(point, radius + 6f, 0f, MathF.Tau, 36, color, 3f, antialiased: true);
                DrawCircle(point, radius, color, antialiased: true);
                if (direction.LengthSquared() > 0.001f) DrawLine(point, point + direction.Normalized() * (radius + 18f), color, 4f, antialiased: true);
            }

            private void DrawSegmentedHealth(Vector2 center, float width, int health, int maxHealth, Color color)
            {
                const int segments = 5;
                const float gap = 2f;
                var segmentWidth = (width - gap * (segments - 1)) / segments;
                var ratio = health / Math.Max(1f, maxHealth);
                for (var index = 0; index < segments; index++)
                {
                    var x = center.X - width * 0.5f + index * (segmentWidth + gap);
                    var filled = ratio > index / (float)segments;
                    DrawRect(new Rect2(x, center.Y, segmentWidth, 5f), filled ? color : new Color("383d38"));
                }
            }

            private void ApplyWorldSnapshot(WorldSnapshot snapshot)
            {
                if (_world is not null && snapshot.Tick <= _world.Tick) return;
                if (_world is not null)
                {
                    foreach (var monster in snapshot.Monsters)
                    {
                        var previous = _world.Monsters.Find(value => value.MonsterId == monster.MonsterId);
                        if (previous is not null && monster.Health < previous.Health) AddHitEffect(monster.X, monster.Y);
                    }
                    foreach (var previous in _world.Monsters)
                    {
                        if (snapshot.Monsters.Find(value => value.MonsterId == previous.MonsterId) is null) AddHitEffect(previous.X, previous.Y);
                    }
                    foreach (var player in snapshot.Players)
                    {
                        var previous = _world.Players.Find(value => value.PlayerId == player.PlayerId);
                        if (previous is not null && player.Health < previous.Health) AddHitEffect(player.X, player.Y);
                    }
                }
                _world = snapshot;
                RefreshHud();
                QueueRedraw();
            }

            private void AddHitEffect(float x, float y) => _hitEffects.Add(new HitEffect(x, y, Time.GetTicksMsec() / 1000.0 + HitEffectDuration));

            private sealed class HitEffect
            {
                public HitEffect(float x, float y, double expiresAt) { X = x; Y = y; ExpiresAt = expiresAt; }
                public float X { get; }
                public float Y { get; }
                public double ExpiresAt { get; }
            }

            private async void OnConnectPressed() => await ConnectAsync();

            private async Task ConnectAsync()
            {
                if (_exiting || _loginPending || _client is not null) return;
                var name = _nameField.Text.Trim();
                if (name.Length is < 1 or > 20) { _statusLabel.Text = "Name must contain 1 to 20 characters."; return; }
                _loginPending = true;
                _connectButton.Disabled = true;
                _connectButton.Text = "CONNECTING...";
                _statusLabel.Text = "Connecting...";
                var lifetime = new CancellationTokenSource();
                _cts = lifetime;
                try
                {
                    var client = new GameClient(CreateLakonaGameClientOptions());
                    _client = client;
                    await client.ConnectAsync(lifetime.Token);
                    if (!IsCurrentConnection(lifetime)) return;
                    var reply = await client.LoginAsync(name);
                    if (!IsCurrentConnection(lifetime)) return;
                    if (!reply.Success) { _statusLabel.Text = reply.Error; return; }
                    _localPlayerId = reply.PlayerId;
                    _world = reply.World;
                    _hitEffects.Clear();
                    ShowGame();
                }
                catch (Exception ex)
                {
                    if (IsCurrentConnection(lifetime)) _statusLabel.Text = $"Connection failed: {ex.Message}";
                }
                finally
                {
                    if (IsCurrentConnection(lifetime))
                    {
                        _loginPending = false;
                        _connectButton.Disabled = false;
                        _connectButton.Text = "PLAY";
                        if (_localPlayerId == 0) await DisposeClientAsync();
                    }
                }
            }

            private async Task RunHeadlessSmokeAsync()
            {
                if (_exiting || _loginPending || _client is not null) return;
                var name = System.Environment.GetEnvironmentVariable("LAKONA_GODOT_SMOKE_NAME");
                if (string.IsNullOrWhiteSpace(name)) name = "godot-arena-smoke";
                _loginPending = true;
                var lifetime = new CancellationTokenSource();
                _cts = lifetime;
                try
                {
                    var client = new GameClient(CreateLakonaGameClientOptions());
                    _client = client;
                    await client.ConnectAsync(lifetime.Token);
                    if (!IsCurrentConnection(lifetime)) return;
                    var reply = await client.LoginAsync(name);
                    if (!IsCurrentConnection(lifetime)) return;
                    if (!reply.Success) throw new InvalidOperationException(reply.Error);
                    await client.DisposeAsync();
                    if (!IsCurrentConnection(lifetime)) return;
                    GD.Print($"Arena smoke ok: player {reply.PlayerId}.");
                    GetTree().Quit(0);
                }
                catch (Exception ex)
                {
                    if (IsCurrentConnection(lifetime))
                    {
                        GD.PrintErr($"Connect failed: {ex.Message}");
                        GetTree().Quit(1);
                    }
                }
                finally { if (IsCurrentConnection(lifetime)) await DisposeClientAsync(); }
            }

            private static bool IsHeadlessSmokeEnabled()
            {
                var value = System.Environment.GetEnvironmentVariable("LAKONA_GODOT_SMOKE");
                return string.Equals(value, "1", StringComparison.Ordinal) ||
                       (bool.TryParse(value, out var enabled) && enabled);
            }

            private async Task SendInputAsync(Vector2 direction)
            {
                var client = _client;
                if (_exiting || client is null || _loginPending) return;
                _inputPending = true;
                try { await client.SubmitInputAsync(direction.X, direction.Y); }
                catch (Exception)
                {
                    if (!_exiting && ReferenceEquals(_client, client))
                    {
                        ShowLogin("Connection lost. Re-enter your name to reconnect.");
                        await DisposeClientAsync();
                    }
                }
                finally { if (!_exiting && ReferenceEquals(_client, client)) _inputPending = false; }
            }

            private void RefreshHud()
            {
                var player = _world?.Players.Find(value => value.PlayerId == _localPlayerId);
                if (player is null) return;
                _playerLabel.Text = player.Name;
                _scoreLabel.Text = $"SCORE {player.Score}";
                _healthLabel.Text = player.IsAlive ? $"{player.Health} / {player.MaxHealth} HP" : $"RESPAWN {player.RespawnSeconds:0.0}s";
                _healthBar.Value = player.IsAlive ? 100.0 * player.Health / Math.Max(1, player.MaxHealth) : 0.0;
            }

            private void ShowGame()
            {
                _loginPanel.Visible = false;
                _hud.Visible = true;
                _playerColor.Color = PlayerColor(_localPlayerId);
                RefreshHud();
                QueueRedraw();
            }

            private void ShowLogin(string status)
            {
                _localPlayerId = 0;
                _world = null;
                _hitEffects.Clear();
                if (IsInstanceValid(_loginPanel)) _loginPanel.Visible = true;
                if (IsInstanceValid(_hud)) _hud.Visible = false;
                if (IsInstanceValid(_statusLabel)) _statusLabel.Text = status;
                QueueRedraw();
            }

            private Vector2 CameraCenter(Rect2 arena)
            {
                var local = _world!.Players.Find(player => player.PlayerId == _localPlayerId);
                if (local is null) return new Vector2(_world.Width * 0.5f, _world.Height * 0.5f);
                var visibleHeight = MathF.Min(_world.Height, 12f);
                var visibleWidth = MathF.Min(_world.Width, visibleHeight * arena.Size.X / MathF.Max(1f, arena.Size.Y));
                // Keep the local marker and facing indicator inside the play area.
                var inset = 32f * visibleHeight / MathF.Max(1f, arena.Size.Y);
                var halfWidth = MathF.Max(0, visibleWidth * 0.5f - inset);
                var halfHeight = MathF.Max(0, visibleHeight * 0.5f - inset);
                var centerX = Math.Clamp(local.X, halfWidth, _world.Width - halfWidth);
                var centerY = Math.Clamp(local.Y, halfHeight, _world.Height - halfHeight);
                return new Vector2(centerX, centerY);
            }

            private Vector2 WorldToScreen(Rect2 arena, float x, float y)
            {
                var visibleHeight = MathF.Min(_world!.Height, 12f);
                var visibleWidth = MathF.Min(_world.Width, visibleHeight * arena.Size.X / MathF.Max(1f, arena.Size.Y));
                var scale = MathF.Min(arena.Size.X / visibleWidth, arena.Size.Y / visibleHeight);
                var camera = CameraCenter(arena);
                return arena.GetCenter() + new Vector2((x - camera.X) * scale, -(y - camera.Y) * scale);
            }

            private static Color PlayerColor(long playerId)
            {
                var palette = new[] { new Color("bee31c"), new Color("45a7ff"), new Color("f4f1e2"), new Color("9b7cff"), new Color("35d0ba"), new Color("ffb238"), new Color("e97cb3") };
                unchecked
                {
                    uint hash = 2166136261;
                    foreach (var ch in playerId.ToString(System.Globalization.CultureInfo.InvariantCulture)) { hash ^= ch; hash *= 16777619; }
                    return palette[(int)(hash % (uint)palette.Length)];
                }
            }

            private LakonaGameClientOptions CreateLakonaGameClientOptions()
            {
                var options = new LakonaGameClientOptions({{transportExpression}}, {{serializerExpression}})
                {
                    LoggerFactory = ClientLoggerFactory
                };
                return options.UseSecurity(ConfigureTransportSecurity);
            }
            {{ClientTransportTemplates.PathHelper(spec.Transport)}}
            private static void ConfigureTransportSecurity(TransportSecurityConfig security) { security.EnableCompression = false; security.EnableEncryption = false; security.EncryptionKeyBase64 = null; }

            private bool IsCurrentConnection(CancellationTokenSource lifetime)
                => !_exiting && ReferenceEquals(_cts, lifetime);

            private async Task DisposeClientAsync()
            {
                var client = _client; _client = null;
                var lifetime = _cts; _cts = null;
                _loginPending = false;
                _inputPending = false;
                try
                {
                    try { lifetime?.Cancel(); }
                    finally { if (client is not null) await client.DisposeAsync(); }
                }
                catch (Exception ex) { GD.PrintErr($"Connection cleanup failed: {ex}"); }
                finally { lifetime?.Dispose(); }
            }

            public override void _ExitTree()
            {
                _exiting = true;
                _ = DisposeClientAsync();
            }
        }
        """;
    }

    private static string RenderTransportUsing(TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "using Lakona.Rpc.Transport.Tcp;",
        TransportKind.WebSocket => "using Lakona.Rpc.Transport.WebSocket;",
        TransportKind.Kcp => "using Lakona.Rpc.Transport.Kcp;",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string RenderSerializerUsing(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "using Lakona.Rpc.Serializer.Json;",
        SerializerKind.MemoryPack => "using Lakona.Rpc.Serializer.MemoryPack;",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };

    private static string RenderTransportExpression(TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "new TcpTransport(_serverHost, _serverPort)",
        TransportKind.WebSocket => "new WsTransport($\"ws://{_serverHost}:{_serverPort}{NormalizePath(_serverPath)}\")",
        TransportKind.Kcp => "new KcpTransport(_serverHost, _serverPort)",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string RenderSerializerExpression(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "new JsonRpcSerializer()",
        SerializerKind.MemoryPack => "new MemoryPackRpcSerializer()",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };
}
