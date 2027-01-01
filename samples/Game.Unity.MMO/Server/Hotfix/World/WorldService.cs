using Game.Unity.MMO.Server.App.World;
using Lakona.Game.Abstractions;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Server.App.Generated;
using Shared.Interfaces;
using Microsoft.Extensions.Logging;

namespace Game.Unity.MMO.Server.Hotfix.World;

[HotfixService(typeof(IWorldService))]
internal sealed class WorldService
{
    private readonly ActorAccess _actors;

    private readonly ILogger<WorldService> _logger;

    public WorldService(ActorAccess actors, ILogger<WorldService> logger)
    {
        _actors = actors;
        _logger = logger;
    }

    public async ValueTask<EnterWorldReply> EnterWorldAsync(WorldServiceCall<EnterWorldRequest> call)
    {
        var name = (call.Request.CharacterName ?? "").Trim();
        if (name.Length is < 1 or > 24)
        {
            return new EnterWorldReply { Code = 1, Message = "Character name must contain 1-24 characters." };
        }

        var characterId = NormalizeCharacterId(name);
        var result = await _actors.Startup<ZoneActor>(new ZoneId(WorldProtocol.DefaultZoneId)).CallAsync(
            static behavior => behavior.EnterAsync,
            new ZoneEnterRequest
            {
                CharacterId = characterId,
                CharacterName = name,
                ConnectionId = call.ConnectionId,
                CurrentSession = call.CurrentSession
            }).ConfigureAwait(false);
        if (result.ReplacedSession is { } previous)
        {
            // Expiry may call the zone again. Retire the old session outside
            // the actor turn and never report committed admission as failed.
            try
            {
                await call.GameServer.TerminateSessionAsync(previous, SessionTerminationReason.ReplacedByNewLogin)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Could not close the replaced world session.");
            }
        }
        return new EnterWorldReply
        {
            Code = result.Accepted ? 0 : 2,
            Message = result.Message,
            CharacterId = characterId,
            ZoneId = WorldProtocol.DefaultZoneId,
            Snapshot = result.Snapshot
        };
    }

    public async ValueTask SubmitCommandAsync(WorldServiceCall<CharacterCommand> call)
    {
        var session = call.CurrentSession;
        if (session is null) return;
        await _actors.Startup<ZoneActor>(new ZoneId(WorldProtocol.DefaultZoneId)).CallAsync(
            static behavior => behavior.SubmitCommandAsync,
            new ZoneCommandRequest { CharacterId = session.Value.OwnerKey, Session = session.Value, Command = call.Request }).ConfigureAwait(false);
    }

    public async ValueTask LeaveWorldAsync(WorldServiceCall<LeaveWorldRequest> call)
    {
        var session = call.CurrentSession;
        if (session is null) return;
        await _actors.Startup<ZoneActor>(new ZoneId(WorldProtocol.DefaultZoneId)).CallAsync(
            static behavior => behavior.LeaveAsync,
            new ZoneLeaveRequest { CharacterId = session.Value.OwnerKey, Session = session.Value }).ConfigureAwait(false);
    }

    private static string NormalizeCharacterId(string name)
    {
        var chars = name.ToLowerInvariant().Where(static ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').ToArray();
        var slug = new string(chars);
        return string.IsNullOrWhiteSpace(slug) ? $"character-{Guid.NewGuid():N}" : $"character-{slug}";
    }
}
