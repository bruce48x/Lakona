using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class UnityClientCodeTemplates
{
    public static string RenderGameClient()
    {
        return """
        #nullable enable
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Client.Generated;
        using Lakona.Game.Client;
        using Lakona.Game.Client.Sessions;
        using Shared.Contracts.Game;

        namespace Client.Game
        {
            public sealed class GameClient : IGameCallback, IAsyncDisposable
            {
                private readonly LakonaGameClient _client;
                // Full snapshots are replaceable; retain only the newest one awaiting the scene thread.
                private WorldSnapshot? _latestSnapshot;

                public GameClient(LakonaGameClientOptions options)
                {
                    _client = new LakonaGameClient(options, this);
                }

                public async Task ConnectAsync(CancellationToken cancellationToken)
                {
                    await _client.ConnectAsync(cancellationToken);
                }

                public async Task<LoginReply> LoginAsync(string playerName)
                {
                    return await _client.Api.Shared.Game.LoginAsync(new LoginRequest { PlayerName = playerName });
                }

                public async ValueTask SubmitInputAsync(float x, float y)
                {
                    await _client.Api.Shared.Game.SubmitInputAsync(new PlayerInput { DirectionX = x, DirectionY = y });
                }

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

                public bool CanSendInput => _client.IsConnected && _client.Snapshot.Phase == ClientSessionPhase.Active;

                public bool RequiresLogin =>
                    _client.ConnectionState is LakonaGameConnectionState.Disconnected or LakonaGameConnectionState.Disposed ||
                    _client.Snapshot.Phase is ClientSessionPhase.Terminated or ClientSessionPhase.StateLost
                        or ClientSessionPhase.RefreshRequired or ClientSessionPhase.ConnectionFailed;

                public ValueTask DisposeAsync()
                {
                    return _client.DisposeAsync();
                }

                void IGameCallback.OnWorldUpdated(WorldSnapshot snapshot)
                {
                    Interlocked.Exchange(ref _latestSnapshot, snapshot);
                }
            }
        }
        """;
    }

    public static string RenderGameController(LakonaProjectSpec spec)
    {
        var transportUsing = RenderTransportUsing(spec.Transport);
        var serializerUsing = RenderSerializerUsing(spec.Serializer);
        var (captureEndpoint, transportFactory) = ClientTransportTemplates.ArenaTransport(spec.Transport);
        var serializerExpression = RenderSerializerExpression(spec.Serializer);
        var pathField = spec.Transport == TransportKind.WebSocket
            ? """[SerializeField] private string _serverPath = "/ws";"""
            : string.Empty;

        return $$"""
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Lakona.Game.Client;
        using Lakona.Rpc.Client;
        using Lakona.Rpc.Core;
        using Microsoft.Extensions.Logging;
        using Shared.Contracts.Game;
        {{serializerUsing}}
        {{transportUsing}}
        using UnityEngine;
        using UnityEngine.InputSystem;
        using UnityEngine.UIElements;

        namespace Client.Game
        {
            [RequireComponent(typeof(UIDocument))]
            public sealed class GameController : MonoBehaviour
            {
                #if (UNITY_WEBGL || UNITY_MINIGAME) && !UNITY_EDITOR
                // The console provider starts a background writer. A host logger can be supplied here.
                private static readonly ILoggerFactory ClientLoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
                #else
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
                #endif

                [SerializeField] private string _serverHost = "127.0.0.1";
                [SerializeField] private int _serverPort = {{spec.ServerPort}};
                {{pathField}}
                [SerializeField] private InputActionAsset _inputActions = null!;

                private CancellationTokenSource? _cts;
                private InputAction _moveAction = null!;
                private GameClient? _client;
                private WorldSnapshot? _world;
                private long _localPlayerId;
                private TextField? _nameField;
                private Button? _connectButton;
                private Label? _statusLabel;
                private VisualElement? _loginPanel;
                private VisualElement? _hud;
                private VisualElement? _playerColor;
                private Label? _playerLabel;
                private Label? _scoreLabel;
                private Label? _healthLabel;
                private VisualElement? _healthFill;
                private VisualElement? _arenaView;
                private VisualElement? _root;
                private bool _loginPending;
                private bool _exiting;
                private bool _inputPending;
                private bool _moving;
                private bool _stopRequested;
                private bool _paused;
                private bool _unfocused;
                private float _nextInputAt;
                private readonly List<HitEffect> _hitEffects = new();
                private const float HitEffectDuration = 0.22f;

                private void OnEnable()
                {
                    _moveAction = _inputActions.FindAction("Player/Move", true);
                    _moveAction.Enable();
                }

                private void OnDisable()
                {
                    _moveAction?.Disable();
                    RequestInputStop();
                }

                private void OnApplicationPause(bool paused)
                {
                    _paused = paused;
                    if (paused) RequestInputStop();
                }

                private void OnApplicationFocus(bool focused)
                {
                    _unfocused = !focused;
                    if (!focused) RequestInputStop();
                }

                private void RequestInputStop()
                {
                    if (!_moving || _exiting) return;
                    // A late movement must not overwrite the stop. A disabled
                    // component gets no Update, so finish it in the sender.
                    if (_inputPending) _stopRequested = true;
                    else _ = SendInputAsync(0, 0);
                }

                private void Start()
                {
                    var root = GetComponent<UIDocument>().rootVisualElement;
                    _root = root;
                    root.RegisterCallback<GeometryChangedEvent>(OnRootGeometryChanged);
                    _arenaView = root.Q<VisualElement>("arena-view");
                    _nameField = root.Q<TextField>("name-field");
                    _connectButton = root.Q<Button>("connect-button");
                    _statusLabel = root.Q<Label>("status-label");
                    _loginPanel = root.Q<VisualElement>("login-panel");
                    _hud = root.Q<VisualElement>("hud");
                    _playerColor = root.Q<VisualElement>("player-color");
                    _playerLabel = root.Q<Label>("player-label");
                    _scoreLabel = root.Q<Label>("score-label");
                    _healthLabel = root.Q<Label>("health-label");
                    _healthFill = root.Q<VisualElement>("health-fill");
                    if (_arenaView != null) _arenaView.generateVisualContent += GenerateArenaVisualContent;
                    if (_connectButton != null) _connectButton.clicked += OnConnectClicked;
                    _nameField?.RegisterCallback<KeyDownEvent>(evt =>
                    {
                        if (evt.keyCode is KeyCode.Return or KeyCode.KeypadEnter) OnConnectClicked();
                    });
                    ShowLogin(string.Empty);
                }

                private void Update()
                {
                    if (_exiting) return;
                    if (_hitEffects.Count > 0) _arenaView?.MarkDirtyRepaint();
                    if (_client is null || _loginPending) return;
                    if (_client.TryConsumeLatestSnapshot(out var snapshot)) ApplyWorldSnapshot(snapshot);
                    if (_client.RequiresLogin)
                    {
                        ShowLogin("Disconnected. Re-enter your name to reconnect.");
                        _ = DisposeClientAsync();
                        return;
                    }

                    if (_paused || _unfocused || _localPlayerId == 0 || Time.unscaledTime < _nextInputAt || _inputPending || !_client.CanSendInput) return;
                    _nextInputAt = Time.unscaledTime + 0.05f;
                    var direction = _moveAction.ReadValue<Vector2>();
                    var x = direction.x;
                    var y = direction.y;
                    var length = Mathf.Sqrt(x * x + y * y);
                    if (length > 1f) { x /= length; y /= length; }
                    _ = SendInputAsync(x, y);
                }

                private async void OnConnectClicked() => await ConnectAsync();

                private async Task ConnectAsync()
                {
                    if (_exiting || _loginPending || _client != null) return;
                    var name = _nameField?.value?.Trim() ?? "";
                    if (name.Length is < 1 or > 20) { SetStatus("Name must contain 1 to 20 characters."); return; }

                    _loginPending = true;
                    if (_connectButton != null) { _connectButton.SetEnabled(false); _connectButton.text = "CONNECTING..."; }
                    SetStatus("Connecting...");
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
                        if (!reply.Success)
                        {
                            SetStatus(reply.Error);
                            return;
                        }

                        _localPlayerId = reply.PlayerId;
                        _world = reply.World;
                        _hitEffects.Clear();
                        ShowGame();
                    }
                    catch (Exception ex)
                    {
                        if (IsCurrentConnection(lifetime)) SetStatus($"Connection failed: {ex.Message}");
                    }
                    finally
                    {
                        if (IsCurrentConnection(lifetime))
                        {
                            _loginPending = false;
                            if (_connectButton != null) { _connectButton.SetEnabled(true); _connectButton.text = "PLAY"; }
                            if (_localPlayerId == 0) await DisposeClientAsync();
                        }
                    }
                }

                private async Task SendInputAsync(float x, float y)
                {
                    var client = _client;
                    if (_exiting || client is null || _loginPending || _inputPending || !client.CanSendInput) return;
                    _inputPending = true;
                    _moving = x != 0 || y != 0;
                    _stopRequested = false;
                    try { await client.SubmitInputAsync(x, y); }
                    catch (Exception ex)
                    {
                        // Input is replaceable. Only the session or connection can end this login.
                        if (!_exiting && ReferenceEquals(_client, client) && client.CanSendInput)
                            Debug.LogException(ex);
                    }
                    finally
                    {
                        if (!_exiting && ReferenceEquals(_client, client))
                        {
                            _inputPending = false;
                            if (_stopRequested) RequestInputStop();
                        }
                    }
                }

                private void GenerateArenaVisualContent(MeshGenerationContext context)
                {
                    if (_arenaView is null) return;
                    var painter = context.painter2D;
                    var arena = _arenaView.contentRect;
                    if (arena.width <= 1f || arena.height <= 1f) return;
                    DrawArenaBackdrop(painter, arena);
                    if (_world is null || _localPlayerId == 0)
                    {
                        DrawDemoBattle(painter, arena);
                        return;
                    }

                    foreach (var bullet in _world.Bullets)
                    {
                        var point = WorldToScreen(arena, bullet.X, bullet.Y, _world);
                        var direction = new Vector2(bullet.DirectionX, -bullet.DirectionY);
                        if (direction.sqrMagnitude < 0.001f) direction = Vector2.right;
                        direction.Normalize();
                        DrawLine(painter, point - direction * 12f, point + direction * 4f, new Color(0.35f, 0.965f, 0.77f), 3f);
                    }
                    foreach (var monster in _world.Monsters)
                    {
                        var point = WorldToScreen(arena, monster.X, monster.Y, _world);
                        DrawAgent(painter, point, new Color(1f, 0.3f, 0.25f), Vector2.left, 12f);
                        DrawSegmentedHealth(painter, point + new Vector2(0f, -23f), 36f, monster.Health, monster.MaxHealth, new Color(1f, 0.3f, 0.25f));
                    }
                    foreach (var player in _world.Players)
                    {
                        var point = WorldToScreen(arena, player.X, player.Y, _world);
                        var color = PlayerColor(player.PlayerId);
                        var direction = new Vector2(player.DirectionX, -player.DirectionY);
                        if (player.PlayerId == _localPlayerId) DrawRing(painter, point, 25f, new Color(0.35f, 0.965f, 0.77f));
                        DrawAgent(painter, point, player.IsAlive ? color : new Color(color.r, color.g, color.b, 0.35f), direction, player.IsAlive ? 14f : 9f);
                        if (player.PlayerId != _localPlayerId) DrawSegmentedHealth(painter, point + new Vector2(0f, -26f), 42f, player.Health, player.MaxHealth, color);
                    }

                    for (var index = _hitEffects.Count - 1; index >= 0; index--)
                    {
                        var effect = _hitEffects[index];
                        var remaining = effect.ExpiresAt - Time.unscaledTime;
                        if (remaining <= 0f) { _hitEffects.RemoveAt(index); continue; }
                        var progress = 1f - remaining / HitEffectDuration;
                        var alpha = Mathf.Clamp01(remaining / HitEffectDuration);
                        DrawRing(painter, WorldToScreen(arena, effect.X, effect.Y, _world), Mathf.Lerp(16f, 30f, progress), new Color(1f, 0.8f, 0.12f, alpha));
                    }
                }

                private void DrawArenaBackdrop(Painter2D painter, Rect arena)
                {
                    DrawRect(painter, arena, new Color(0.039f, 0.071f, 0.114f));
                    if (_world is null || _localPlayerId == 0) return;
                    // Ground markings share the entity transform, including camera clamping.
                    var origin = WorldToScreen(arena, 0f, 0f, _world);
                    var unit = WorldToScreen(arena, 1f, 0f, _world);
                    var spacing = unit.x - origin.x;
                    var center = WorldToScreen(arena, _world.Width * 0.5f, _world.Height * 0.5f, _world);
                    var radius = Mathf.Min(_world.Width, _world.Height) * spacing * 0.43f;
                    var firstX = arena.xMin + ((origin.x - arena.xMin) % spacing + spacing) % spacing;
                    var firstY = arena.yMin + ((origin.y - arena.yMin) % spacing + spacing) % spacing;
                    for (var x = firstX; x < arena.xMax; x += spacing) DrawRect(painter, new Rect(x, arena.yMin, 1f, arena.height), new Color(1f, 1f, 1f, 0.035f));
                    for (var y = firstY; y < arena.yMax; y += spacing) DrawRect(painter, new Rect(arena.xMin, y, arena.width, 1f), new Color(1f, 1f, 1f, 0.035f));
                    DrawRing(painter, center, radius, new Color(1f, 1f, 1f, 0.12f), 8f);
                    DrawRing(painter, center, radius * 0.58f, new Color(1f, 1f, 1f, 0.1f), 4f);
                    DrawLine(painter, new Vector2(center.x, center.y - radius), new Vector2(center.x, center.y - radius * 0.72f), new Color(1f, 1f, 1f, 0.16f), 4f);
                    DrawLine(painter, new Vector2(center.x, center.y + radius * 0.72f), new Vector2(center.x, center.y + radius), new Color(1f, 1f, 1f, 0.16f), 4f);
                    DrawLine(painter, new Vector2(center.x - radius, center.y), new Vector2(center.x - radius * 0.72f, center.y), new Color(1f, 1f, 1f, 0.16f), 4f);
                    DrawLine(painter, new Vector2(center.x + radius * 0.72f, center.y), new Vector2(center.x + radius, center.y), new Color(1f, 1f, 1f, 0.16f), 4f);
                }

                private static void DrawDemoBattle(Painter2D painter, Rect arena)
                {
                    var width = arena.width;
                    var height = arena.height;
                    var mint = new Color(0.35f, 0.965f, 0.77f);
                    var coral = new Color(1f, 0.37f, 0.32f);
                    var grid = new Color(0.47f, 0.74f, 1f, 0.07f);
                    for (var x = 0f; x < width; x += 40f) DrawLine(painter, new Vector2(x, 0), new Vector2(x, height), grid, 1f);
                    for (var y = 0f; y < height; y += 40f) DrawLine(painter, new Vector2(0, y), new Vector2(width, y), grid, 1f);
                    if (width < 680f) return;
                    var center = new Vector2(width * 0.755f, height * 0.49f);
                    var radius = Mathf.Min(width * 0.212f, height * 0.39f);
                    var scale = radius / 170f;
                    for (var i = 1; i <= 4; i++)
                    {
                        var ring = radius * i / 4f;
                        DrawCircle(painter, center, ring, new Color(0.1f, 0.65f, 0.7f, 0.036f));
                        DrawRing(painter, center, ring, new Color(0.35f, 0.965f, 0.77f, 0.13f), 1f);
                    }
                    for (var i = 0; i < 60; i++)
                    {
                        var angle = i * Mathf.PI / 30f;
                        var axis = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                        DrawLine(painter, center + axis * radius, center + axis * (radius + (i % 5 == 0 ? 9 : 3)), new Color(0.4f, 0.86f, 0.84f, 0.42f), 2f);
                    }
                    var aim = new Vector2(0.8f, -0.6f);
                    var hero = center - aim * (radius * 0.25f);
                    var enemy = center + aim * (radius * 0.78f);
                    DrawCircle(painter, hero, 40f * scale, new Color(0.35f, 0.965f, 0.77f, 0.1f));
                    DrawAgent(painter, hero, mint, aim, 24f * scale);
                    DrawAgent(painter, enemy, coral, -aim, 15f * scale);
                    DrawAgent(painter, center + new Vector2(-0.68f, -0.44f) * radius, coral, new Vector2(1, 1), 11f * scale);
                    DrawAgent(painter, center + new Vector2(0.55f, 0.57f) * radius, coral, new Vector2(-1, -0.55f), 12f * scale);
                    for (var i = 0; i < 3; i++)
                    {
                        var trail = hero + aim * ((61f + 24f * i) * scale);
                        DrawLine(painter, trail, trail + aim * 12f * scale, mint, 4f);
                    }
                    DrawSegmentedHealth(painter, enemy - new Vector2(0f, 30f * scale), 42f * scale, 3, 5, coral);
                }

                private static void DrawAgent(Painter2D painter, Vector2 point, Color color, Vector2 direction, float radius)
                {
                    DrawRing(painter, point, radius + 6f, color, 3f);
                    DrawCircle(painter, point, radius, color);
                    if (direction.sqrMagnitude > 0.001f) DrawLine(painter, point, point + direction.normalized * (radius + 18f), color, 4f);
                }

                private static void DrawSegmentedHealth(Painter2D painter, Vector2 center, float width, int health, int maxHealth, Color color)
                {
                    const int segments = 5;
                    const float gap = 2f;
                    var segmentWidth = (width - gap * (segments - 1)) / segments;
                    var ratio = health / Mathf.Max(1f, maxHealth);
                    for (var index = 0; index < segments; index++)
                    {
                        var x = center.x - width * 0.5f + index * (segmentWidth + gap);
                        var filled = ratio > index / (float)segments;
                        DrawRect(painter, new Rect(x, center.y, segmentWidth, 5f), filled ? color : new Color(0.22f, 0.24f, 0.22f));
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
                    _arenaView?.MarkDirtyRepaint();
                    _world = snapshot;
                    RefreshHud();
                }

                private void AddHitEffect(float x, float y) => _hitEffects.Add(new HitEffect(x, y, Time.unscaledTime + HitEffectDuration));

                private sealed class HitEffect
                {
                    public HitEffect(float x, float y, float expiresAt) { X = x; Y = y; ExpiresAt = expiresAt; }
                    public float X { get; }
                    public float Y { get; }
                    public float ExpiresAt { get; }
                }

                private void RefreshHud()
                {
                    var local = _world?.Players.Find(player => player.PlayerId == _localPlayerId);
                    if (local is null) return;
                    if (_playerLabel != null) _playerLabel.text = local.Name;
                    if (_scoreLabel != null) _scoreLabel.text = $"SCORE {local.Score:N0}";
                    if (_healthLabel != null) _healthLabel.text = local.IsAlive ? $"{local.Health} / {local.MaxHealth} HP" : $"RESPAWN {local.RespawnSeconds:0.0}s";
                    if (_healthFill != null) _healthFill.style.width = Length.Percent(local.IsAlive ? 100f * local.Health / Mathf.Max(1f, local.MaxHealth) : 0f);
                }

                private void ShowLogin(string status)
                {
                    _localPlayerId = 0;
                    _world = null;
                    _hitEffects.Clear();
                    if (_loginPanel != null) _loginPanel.style.display = DisplayStyle.Flex;
                    if (_hud != null) _hud.style.display = DisplayStyle.None;
                    _arenaView?.MarkDirtyRepaint();
                    SetStatus(status);
                }

                private void ShowGame()
                {
                    if (_loginPanel != null) _loginPanel.style.display = DisplayStyle.None;
                    if (_hud != null) _hud.style.display = DisplayStyle.Flex;
                    if (_playerColor != null) _playerColor.style.backgroundColor = PlayerColor(_localPlayerId);
                    RefreshHud();
                    _arenaView?.MarkDirtyRepaint();
                }

                private void OnRootGeometryChanged(GeometryChangedEvent evt)
                {
                    _root?.EnableInClassList("compact", evt.newRect.width < 480f || evt.newRect.height < 320f);
                }

                private void SetStatus(string text) { if (_statusLabel != null) _statusLabel.text = text; }

                private LakonaGameClientOptions CreateLakonaGameClientOptions()
                {
                    {{captureEndpoint}}
                    var options = new LakonaGameClientOptions({{transportFactory}}, {{serializerExpression}})
                    {
                        LoggerFactory = ClientLoggerFactory
                    };
                    return options.UseSecurity(ConfigureTransportSecurity);
                }

                {{ClientTransportTemplates.PathHelper(spec.Transport)}}
                private static void ConfigureTransportSecurity(TransportSecurityConfig security)
                {
                    security.EnableCompression = false;
                    security.EnableEncryption = false;
                    security.EncryptionKeyBase64 = null;
                }

                private Vector2 CameraCenter(Rect arena, WorldSnapshot world)
                {
                    var local = world.Players.Find(player => player.PlayerId == _localPlayerId);
                    if (local is null) return new Vector2(world.Width * 0.5f, world.Height * 0.5f);
                    var visibleHeight = Mathf.Min(world.Height, 12f);
                    var visibleWidth = Mathf.Min(world.Width, visibleHeight * arena.width / Mathf.Max(1f, arena.height));
                    // Keep the local marker and facing indicator inside the play area.
                    var inset = 32f * visibleHeight / Mathf.Max(1f, arena.height);
                    var halfWidth = Mathf.Max(0, visibleWidth * 0.5f - inset);
                    var halfHeight = Mathf.Max(0, visibleHeight * 0.5f - inset);
                    var centerX = Mathf.Clamp(local.X, halfWidth, world.Width - halfWidth);
                    var centerY = Mathf.Clamp(local.Y, halfHeight, world.Height - halfHeight);
                    return new Vector2(centerX, centerY);
                }

                private Vector2 WorldToScreen(Rect arena, float x, float y, WorldSnapshot world)
                {
                    var visibleHeight = Mathf.Min(world.Height, 12f);
                    var visibleWidth = Mathf.Min(world.Width, visibleHeight * arena.width / Mathf.Max(1f, arena.height));
                    var scale = Mathf.Min(arena.width / visibleWidth, arena.height / visibleHeight);
                    var camera = CameraCenter(arena, world);
                    return arena.center + new Vector2((x - camera.x) * scale, -(y - camera.y) * scale);
                }

                private static Color PlayerColor(long playerId)
                {
                    var palette = new[]
                    {
                        new Color(0.75f, 0.89f, 0.11f),
                        new Color(0.27f, 0.65f, 1f),
                        new Color(0.96f, 0.95f, 0.89f),
                        new Color(0.61f, 0.49f, 1f),
                        new Color(0.21f, 0.82f, 0.73f),
                        new Color(1f, 0.7f, 0.22f),
                        new Color(0.91f, 0.49f, 0.7f)
                    };
                    unchecked
                    {
                        uint hash = 2166136261;
                        foreach (var ch in playerId.ToString(System.Globalization.CultureInfo.InvariantCulture)) { hash ^= ch; hash *= 16777619; }
                        return palette[(int)(hash % (uint)palette.Length)];
                    }
                }

                private static void DrawCircle(Painter2D painter, Vector2 center, float radius, Color color)
                {
                    painter.fillColor = color;
                    painter.BeginPath();
                    painter.Arc(center, radius, 0f, 360f);
                    painter.Fill();
                }

                private static void DrawRing(Painter2D painter, Vector2 center, float radius, Color color, float width = 3f)
                {
                    painter.strokeColor = color;
                    painter.lineWidth = width;
                    painter.BeginPath();
                    painter.Arc(center, radius, 0f, 360f);
                    painter.Stroke();
                }

                private static void DrawRect(Painter2D painter, Rect rect, Color color)
                {
                    painter.fillColor = color;
                    painter.BeginPath();
                    painter.MoveTo(new Vector2(rect.xMin, rect.yMin));
                    painter.LineTo(new Vector2(rect.xMax, rect.yMin));
                    painter.LineTo(new Vector2(rect.xMax, rect.yMax));
                    painter.LineTo(new Vector2(rect.xMin, rect.yMax));
                    painter.ClosePath();
                    painter.Fill();
                }

                private static void DrawLine(Painter2D painter, Vector2 from, Vector2 to, Color color, float width)
                {
                    painter.strokeColor = color;
                    painter.lineWidth = width;
                    painter.BeginPath();
                    painter.MoveTo(from);
                    painter.LineTo(to);
                    painter.Stroke();
                }

                private bool IsCurrentConnection(CancellationTokenSource lifetime)
                    => !_exiting && ReferenceEquals(_cts, lifetime);

                private async Task DisposeClientAsync()
                {
                    var client = _client; _client = null;
                    var lifetime = _cts; _cts = null;
                    _loginPending = false;
                    _inputPending = false;
                    _moving = _stopRequested = false;
                    try
                    {
                        try { lifetime?.Cancel(); }
                        finally { if (client != null) await client.DisposeAsync(); }
                    }
                    catch (Exception ex) { Debug.LogException(ex); }
                    finally { lifetime?.Dispose(); }
                }

                private void OnDestroy()
                {
                    _exiting = true;
                    if (_arenaView != null) _arenaView.generateVisualContent -= GenerateArenaVisualContent;
                    if (_root != null) _root.UnregisterCallback<GeometryChangedEvent>(OnRootGeometryChanged);
                    _ = DisposeClientAsync();
                }
            }
        }
        """;
    }

    public static string RenderDefaultSceneLoader()
    {
        return """
        using UnityEditor;
        using UnityEditor.SceneManagement;
        using UnityEngine;

        [InitializeOnLoad]
        public static class DefaultSceneLoader
        {
            private const string TargetScenePath = "Assets/Scenes/Game.unity";

            static DefaultSceneLoader()
            {
                EditorApplication.delayCall += EnsureDefaultScene;
            }

            private static void EnsureDefaultScene()
            {
                if (Application.isBatchMode)
                {
                    return;
                }

                var initKey = $"Lakona.GameScene.Initialized:{Application.dataPath}";
                if (EditorPrefs.HasKey(initKey))
                {
                    return;
                }

                var sceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(TargetScenePath);
                if (sceneAsset == null)
                {
                    Debug.LogWarning($"[Lakona.Tool] Missing default Game scene at path: {TargetScenePath}");
                    return;
                }

                if (EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    return;
                }

                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    return;
                }

                if (EditorSceneManager.GetActiveScene().path != TargetScenePath)
                {
                    EditorSceneManager.OpenScene(TargetScenePath, OpenSceneMode.Single);
                    Debug.Log($"[Lakona.Tool] Opened default Game scene: {TargetScenePath}");
                }

                EditorPrefs.SetBool(initKey, true);
            }
        }
        """;
    }

    public static string RenderNuGetPackageImportGuard()
    {
        return """
        #if UNITY_EDITOR
        #nullable enable
        using System;
        using System.Collections.Generic;
        using UnityEditor;
        using UnityEditor.Compilation;

        [InitializeOnLoad]
        internal sealed class LakonaGameNuGetPackageImportGuard : AssetPostprocessor
        {
            private const string PreferredRuntimeTfm = "netstandard2.1";
            private const string FallbackRuntimeTfm = "netstandard2.0";

            private static readonly string[] ForbiddenTfms =
            {
                "net10.0", "net9.0", "net8.0", "net7.0", "net6.0",
                "net472", "net48", "net481"
            };

            private static readonly string[] KnownAnalyzerPackageIds =
            {
                "MemoryPack.Generator",
                "Microsoft.CodeAnalysis.Common",
                "Microsoft.CodeAnalysis.CSharp"
            };

            static LakonaGameNuGetPackageImportGuard()
            {
                ApplyNuGetPluginPolicy();
            }

            private static void OnPostprocessAllAssets(
                string[] importedAssets,
                string[] deletedAssets,
                string[] movedAssets,
                string[] movedFromAssetPaths)
            {
                var touched = false;
                foreach (var assetPath in importedAssets)
                {
                    touched |= TryApplyPolicy(assetPath);
                }

                foreach (var assetPath in movedAssets)
                {
                    touched |= TryApplyPolicy(assetPath);
                }

                if (touched)
                {
                    CompilationPipeline.RequestScriptCompilation();
                }
            }

            private static void ApplyNuGetPluginPolicy()
            {
                var changed = false;
                AssetDatabase.StartAssetEditing();
                try
                {
                    var pluginGuids = AssetDatabase.FindAssets("t:PluginImporter", new[] { "Assets/Packages" });
                    foreach (var guid in pluginGuids)
                    {
                        var assetPath = AssetDatabase.GUIDToAssetPath(guid);
                        changed |= TryApplyPolicy(assetPath);
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                }

                if (changed)
                {
                    CompilationPipeline.RequestScriptCompilation();
                }
            }

            private static bool TryApplyPolicy(string assetPath)
            {
                var normalizedPath = assetPath.Replace('\\', '/');
                if (!normalizedPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    normalizedPath.IndexOf("Assets/Packages/", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return false;
                }

                var importer = AssetImporter.GetAtPath(assetPath) as PluginImporter;
                if (importer == null)
                {
                    return false;
                }

                if (IsAnalyzerOrGeneratorPlugin(normalizedPath))
                {
                    return DisableAllPlatforms(importer);
                }

                if (TryGetLibAsset(normalizedPath, out var packageRoot, out var tfm, out var fileName))
                {
                    if (IsForbiddenTfm(tfm))
                    {
                        return DisableAllPlatforms(importer);
                    }

                    if (IsPreferredRuntimeTfm(tfm))
                    {
                        return EnableRuntimePlugin(importer);
                    }

                    if (IsFallbackRuntimeTfm(tfm))
                    {
                        return HasHigherPriorityRuntimeSibling(packageRoot, fileName)
                            ? DisableAllPlatforms(importer)
                            : EnableRuntimePlugin(importer);
                    }
                }

                return false;
            }

            private static bool IsAnalyzerOrGeneratorPlugin(string normalizedPath)
            {
                return normalizedPath.IndexOf("/analyzers/", StringComparison.OrdinalIgnoreCase) >= 0
                    || normalizedPath.IndexOf(".Generator.dll", StringComparison.OrdinalIgnoreCase) >= 0
                    || normalizedPath.EndsWith(".Generators.dll", StringComparison.OrdinalIgnoreCase)
                    || normalizedPath.EndsWith(".SourceGeneration.dll", StringComparison.OrdinalIgnoreCase)
                    || IsKnownAnalyzerPackage(normalizedPath);
            }

            private static bool IsKnownAnalyzerPackage(string normalizedPath)
            {
                foreach (var packageId in KnownAnalyzerPackageIds)
                {
                    var packageMarker = "Assets/Packages/" + packageId + ".";
                    if (normalizedPath.IndexOf(packageMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }

                return false;
            }

            private static bool TryGetLibAsset(
                string normalizedPath,
                out string packageRoot,
                out string tfm,
                out string fileName)
            {
                const string marker = "/lib/";
                var libIndex = normalizedPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (libIndex < 0)
                {
                    packageRoot = string.Empty;
                    tfm = string.Empty;
                    fileName = string.Empty;
                    return false;
                }

                var start = libIndex + marker.Length;
                var end = normalizedPath.IndexOf('/', start);
                if (end < 0)
                {
                    packageRoot = string.Empty;
                    tfm = string.Empty;
                    fileName = string.Empty;
                    return false;
                }

                var fileStart = normalizedPath.LastIndexOf('/') + 1;
                if (fileStart <= end)
                {
                    packageRoot = string.Empty;
                    tfm = string.Empty;
                    fileName = string.Empty;
                    return false;
                }

                packageRoot = normalizedPath.Substring(0, libIndex);
                tfm = normalizedPath.Substring(start, end - start);
                fileName = normalizedPath.Substring(fileStart);
                return true;
            }

            private static bool IsPreferredRuntimeTfm(string tfm) =>
                string.Equals(tfm, PreferredRuntimeTfm, StringComparison.OrdinalIgnoreCase);

            private static bool IsFallbackRuntimeTfm(string tfm) =>
                string.Equals(tfm, FallbackRuntimeTfm, StringComparison.OrdinalIgnoreCase);

            private static bool IsForbiddenTfm(string tfm) =>
                Array.Exists(ForbiddenTfms, candidate => string.Equals(candidate, tfm, StringComparison.OrdinalIgnoreCase));

            private static bool HasHigherPriorityRuntimeSibling(string packageRoot, string fileName)
            {
                var preferredPath = packageRoot + "/lib/" + PreferredRuntimeTfm + "/" + fileName;
                return AssetDatabase.LoadMainAssetAtPath(preferredPath) != null;
            }

            private static bool DisableAllPlatforms(PluginImporter importer)
            {
                var changed = false;

                if (importer.GetCompatibleWithAnyPlatform())
                {
                    importer.SetCompatibleWithAnyPlatform(false);
                    changed = true;
                }

                if (importer.GetCompatibleWithEditor())
                {
                    importer.SetCompatibleWithEditor(false);
                    changed = true;
                }

                foreach (var target in EnumerateBuildTargets())
                {
                    if (TryGetCompatibleWithPlatform(importer, target))
                    {
                        changed |= TrySetCompatibleWithPlatform(importer, target, false);
                    }
                }

                if (!changed)
                {
                    return false;
                }

                importer.SaveAndReimport();
                return true;
            }

            private static bool EnableRuntimePlugin(PluginImporter importer)
            {
                if (importer.GetCompatibleWithAnyPlatform())
                {
                    return false;
                }

                importer.SetCompatibleWithAnyPlatform(true);
                importer.SaveAndReimport();
                return true;
            }

            private static IEnumerable<BuildTarget> EnumerateBuildTargets()
            {
                foreach (BuildTarget target in Enum.GetValues(typeof(BuildTarget)))
                {
                    if (target == BuildTarget.NoTarget)
                    {
                        continue;
                    }

                    yield return target;
                }
            }

            private static bool TryGetCompatibleWithPlatform(PluginImporter importer, BuildTarget target)
            {
                try
                {
                    return importer.GetCompatibleWithPlatform(target);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
                {
                    return false;
                }
            }

            private static bool TrySetCompatibleWithPlatform(PluginImporter importer, BuildTarget target, bool enabled)
            {
                try
                {
                    importer.SetCompatibleWithPlatform(target, enabled);
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
                {
                    return false;
                }
            }
        }
        #endif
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

    private static string RenderSerializerExpression(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "new JsonRpcSerializer()",
        SerializerKind.MemoryPack => "new MemoryPackRpcSerializer()",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };
}
