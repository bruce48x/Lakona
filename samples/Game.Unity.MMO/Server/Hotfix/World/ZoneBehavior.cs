using Game.Unity.MMO.Server.App.World;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Sessions;
using Shared.Interfaces;

namespace Game.Unity.MMO.Server.Hotfix.World;

public delegate ValueTask<GameSessionKey> StartWorldSession(string characterId, string connectionId);

[HotfixBehaviorOf(typeof(ZoneActor))]
public sealed partial class ZoneBehavior
{
    [global::Lakona.Game.Server.Hotfix.Abstractions.ActorTimer]
    private ValueTask OnTimerAsync(ZoneActor self, TimerTick tick) =>
        TickAsync(self, new ZoneTickRequest());

    private const int RespawnTickCount = 30;
    private readonly ZoneNotifier _notifier;
    private readonly StartWorldSession _startSession;

    public ZoneBehavior(ZoneNotifier notifier, StartWorldSession startSession)
    {
        _notifier = notifier;
        _startSession = startSession;
    }

    [ActorStart]
    public ValueTask StartAsync(ZoneActor self, ActorStartCall call)
    {
        EnsureMonsters(self);
        if (!self.SimulationTimerId.IsValid)
        {
            self.SimulationTimerId = self.CreatePeriodicTimer(
                static (ZoneBehavior behavior) => behavior.OnTimerAsync,
                TimeSpan.Zero,
                TimeSpan.FromSeconds(WorldProtocol.TickIntervalSeconds));
        }
        return default;
    }

    [ActorStop]
    public ValueTask StopAsync(ZoneActor self, ActorStopCall call)
    {
        var timerId = self.SimulationTimerId;
        self.SimulationTimerId = default;
        if (timerId.IsValid)
        {
            self.DestroyTimer(timerId);
        }
        return default;
    }

    public async ValueTask<ZoneEnterResult> EnterAsync(
        ZoneActor self,
        ZoneEnterRequest request)
    {
        self.Entities.TryGetValue(request.CharacterId, out var character);
        if (request.CurrentSession is { } current &&
            (character is not { HasSession: true } || character.Session != current))
        {
            return new ZoneEnterResult { Message = "This connection cannot take over another character." };
        }

        // The slot belongs to the admitted character until leave or expiry.
        var characterCount = self.Entities.Values.Count(static entity => !entity.IsMonster);
        if (character is null && characterCount >= WorldProtocol.MaxCharacters)
        {
            return new ZoneEnterResult { Message = "The zone has reached its character capacity." };
        }

        var isNew = character is null;
        if (character is null)
        {
            var spawnIndex = characterCount;
            character = new ZoneEntity
            {
                EntityId = request.CharacterId,
                Name = request.CharacterName,
                X = -6f + spawnIndex % 6 * 2f,
                Y = -4f + spawnIndex / 6 * 2f,
                Health = WorldProtocol.CharacterMaxHealth,
                MaxHealth = WorldProtocol.CharacterMaxHealth
            };
        }

        // This sample hosts the WebSocket endpoint and the zone on one node.
        // Prepare the reply before binding, within the same serialized turn.
        var result = new ZoneEnterResult
        {
            Accepted = true,
            Message = "Entered the authoritative world.",
            Snapshot = BuildInterestSnapshot(self, character, isNew)
        };
        var view = result.Snapshot.Entities.Single(e => e.EntityId == character.EntityId);
        view.Name = request.CharacterName;
        var session = request.CurrentSession ??
            await _startSession(request.CharacterId, request.ConnectionId).ConfigureAwait(false);
        if (character.Session != session)
        {
            if (character.HasSession) result.ReplacedSession = character.Session;
            // Commands belong to one controller. Health, attack cooldown and
            // respawn progress belong to the character across takeovers.
            character.MoveX = character.MoveY = 0;
            character.PendingAttackTargetId = "";
            view.LastProcessedCommandSequence = character.LastCommandSequence = 0;
        }
        character.Name = request.CharacterName;
        character.Session = session;
        character.HasSession = true;
        if (isNew) self.Entities.Add(character.EntityId, character);
        return result;
    }

    public ValueTask SubmitCommandAsync(
        ZoneActor self,
        ZoneCommandRequest request)
    {
        if (!self.Entities.TryGetValue(request.CharacterId, out var character) ||
            character.IsMonster || !character.HasSession ||
            character.Session != request.Session ||
            request.Command.Sequence <= character.LastCommandSequence ||
            !float.IsFinite(request.Command.MoveX) || !float.IsFinite(request.Command.MoveY))
        {
            return default;
        }

        character.LastCommandSequence = request.Command.Sequence;
        // Widen before multiplying: even finite float components can overflow float squares.
        var length = Math.Sqrt((double)request.Command.MoveX * request.Command.MoveX +
                               (double)request.Command.MoveY * request.Command.MoveY);
        if (length > 1f)
        {
            character.MoveX = (float)(request.Command.MoveX / length);
            character.MoveY = (float)(request.Command.MoveY / length);
        }
        else
        {
            character.MoveX = request.Command.MoveX;
            character.MoveY = request.Command.MoveY;
        }

        if (MathF.Abs(character.MoveX) > 0.001f || MathF.Abs(character.MoveY) > 0.001f)
        {
            character.FacingX = character.MoveX;
            character.FacingY = character.MoveY;
        }

        character.PendingAttackTargetId = request.Command.AttackTargetId ?? "";
        return default;
    }

    public ValueTask LeaveAsync(
        ZoneActor self,
        ZoneLeaveRequest request)
    {
        if (self.Entities.TryGetValue(request.CharacterId, out var character) &&
            !character.IsMonster && character.Session == request.Session)
        {
            self.Entities.Remove(request.CharacterId);
        }

        return default;
    }

    public ValueTask TickAsync(
        ZoneActor self,
        ZoneTickRequest request)
    {
        _ = request;
        self.ServerTick++;
        SimulateCharacters(self);
        SimulateMonsters(self);
        PublishInterestSnapshots(self);
        return default;
    }

    private static void SimulateCharacters(ZoneActor self)
    {
        foreach (var character in self.Entities.Values.Where(static entity => !entity.IsMonster))
        {
            if (!character.Alive)
            {
                TickRespawn(character, -6f, -4f);
                continue;
            }

            Move(character, character.MoveX, character.MoveY, WorldProtocol.CharacterSpeed);
            ApplyPendingAttack(self, character);
        }
    }

    private static void SimulateMonsters(ZoneActor self)
    {
        foreach (var monster in self.Entities.Values.Where(static entity => entity.IsMonster))
        {
            if (!monster.Alive)
            {
                TickRespawn(monster, monster.EntityId.EndsWith("1", StringComparison.Ordinal) ? 5f : 9f, 3f);
                continue;
            }

            var target = self.Entities.Values
                .Where(static entity => !entity.IsMonster && entity.Alive && entity.HasSession)
                .OrderBy(entity => DistanceSquared(monster, entity))
                .FirstOrDefault();
            if (target is null) continue;

            var dx = target.X - monster.X;
            var dy = target.Y - monster.Y;
            var distance = MathF.Sqrt(dx * dx + dy * dy);
            if (distance > 1.4f)
            {
                Move(monster, dx / distance, dy / distance, WorldProtocol.MonsterSpeed);
            }
            else if (self.ServerTick % 10 == 0)
            {
                Damage(target, 8);
            }
        }
    }

    private static void ApplyPendingAttack(ZoneActor self, ZoneEntity attacker)
    {
        var targetId = attacker.PendingAttackTargetId;
        attacker.PendingAttackTargetId = "";
        if (string.IsNullOrWhiteSpace(targetId) ||
            !self.Entities.TryGetValue(targetId, out var target) ||
            !target.Alive ||
            self.ServerTick < attacker.NextAttackTick)
        {
            return;
        }

        var distanceSquared = DistanceSquared(attacker, target);
        if (!float.IsFinite(distanceSquared) ||
            distanceSquared > WorldProtocol.AttackRange * WorldProtocol.AttackRange)
        {
            return;
        }

        attacker.NextAttackTick = self.ServerTick + WorldProtocol.AttackCooldownTicks;
        Damage(target, WorldProtocol.AttackDamage);
    }

    private static void Damage(ZoneEntity target, int amount)
    {
        target.Health = Math.Max(0, target.Health - amount);
        if (target.Health == 0)
        {
            target.Alive = false;
            target.RespawnTicks = RespawnTickCount;
            target.MoveX = 0f;
            target.MoveY = 0f;
        }
    }

    private static void TickRespawn(ZoneEntity entity, float spawnX, float spawnY)
    {
        if (--entity.RespawnTicks > 0) return;
        entity.X = spawnX;
        entity.Y = spawnY;
        entity.Health = entity.MaxHealth;
        entity.Alive = true;
    }

    private static void Move(ZoneEntity entity, float x, float y, float speed)
    {
        entity.X = Math.Clamp(entity.X + x * speed * WorldProtocol.TickIntervalSeconds, -WorldProtocol.WorldHalfExtent, WorldProtocol.WorldHalfExtent);
        entity.Y = Math.Clamp(entity.Y + y * speed * WorldProtocol.TickIntervalSeconds, -WorldProtocol.WorldHalfExtent, WorldProtocol.WorldHalfExtent);
        if (MathF.Abs(x) > 0.001f || MathF.Abs(y) > 0.001f)
        {
            entity.FacingX = x;
            entity.FacingY = y;
        }
    }

    private void PublishInterestSnapshots(ZoneActor self)
    {
        foreach (var character in self.Entities.Values.Where(static entity => !entity.IsMonster && entity.HasSession))
        {
            _notifier.Snapshot(character.Session, BuildInterestSnapshot(self, character));
        }
    }

    private static WorldSnapshot BuildInterestSnapshot(ZoneActor self, ZoneEntity observer, bool includeNewObserver = false)
    {
        var radiusSquared = WorldProtocol.InterestRadius * WorldProtocol.InterestRadius;
        IEnumerable<ZoneEntity> candidates = self.Entities.Values;
        if (includeNewObserver) candidates = candidates.Append(observer);
        return new WorldSnapshot
        {
            ZoneId = self.Context.Key,
            ServerTick = self.ServerTick,
            TickIntervalSeconds = WorldProtocol.TickIntervalSeconds,
            WorldHalfExtent = WorldProtocol.WorldHalfExtent,
            Entities = candidates
                .Where(entity => ReferenceEquals(entity, observer) || DistanceSquared(observer, entity) <= radiusSquared)
                .OrderBy(static entity => entity.EntityId, StringComparer.Ordinal)
                .Select(static entity => new EntityState
                {
                    EntityId = entity.EntityId,
                    Name = entity.Name,
                    Kind = entity.IsMonster ? EntityKind.Monster : EntityKind.Character,
                    X = entity.X,
                    Y = entity.Y,
                    FacingX = entity.FacingX,
                    FacingY = entity.FacingY,
                    Health = entity.Health,
                    MaxHealth = entity.MaxHealth,
                    Alive = entity.Alive,
                    LastProcessedCommandSequence = entity.LastCommandSequence
                }).ToList()
        };
    }

    private static float DistanceSquared(ZoneEntity left, ZoneEntity right)
    {
        var dx = left.X - right.X;
        var dy = left.Y - right.Y;
        return dx * dx + dy * dy;
    }

    private static void EnsureMonsters(ZoneActor self)
    {
        AddMonster(self, "monster-slime-1", "Slime", 5f, 3f);
        AddMonster(self, "monster-slime-2", "Slime", 9f, -3f);
        AddMonster(self, "monster-wolf-1", "Wolf", -1f, 8f);
        AddMonster(self, "monster-slime-3", "Slime", -14f, 5f);
        AddMonster(self, "monster-wolf-2", "Wolf", 16f, 12f);
        AddMonster(self, "monster-golem-1", "Golem", -20f, -10f);
        AddMonster(self, "monster-golem-2", "Golem", 24f, -16f);
        AddMonster(self, "monster-wolf-3", "Wolf", 4f, 22f);
    }

    private static void AddMonster(ZoneActor self, string id, string name, float x, float y)
    {
        if (self.Entities.ContainsKey(id)) return;
        self.Entities.Add(id, new ZoneEntity
        {
            EntityId = id,
            Name = name,
            IsMonster = true,
            X = x,
            Y = y,
            Health = WorldProtocol.MonsterMaxHealth,
            MaxHealth = WorldProtocol.MonsterMaxHealth
        });
    }
}
