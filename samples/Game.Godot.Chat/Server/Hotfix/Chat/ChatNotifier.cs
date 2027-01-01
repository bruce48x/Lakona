using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Sessions;
using Microsoft.Extensions.Logging;
using Shared.Contracts.Chat;

namespace Server.Hotfix.Chat;

[HotfixComponent]
public sealed class ChatNotifier
{
    private readonly IClientNotifications _notifications;
    private readonly ILogger<ChatNotifier> _logger;

    public ChatNotifier(IClientNotifications notifications, ILogger<ChatNotifier> logger)
    {
        _notifications = notifications;
        _logger = logger;
    }

    public void UserJoined(IReadOnlyList<GameSessionKey> recipients, ChatMember member)
    {
        var rejected = new Rejections();
        foreach (var recipient in recipients)
        {
            var status = _notifications.ForSession<ILoginCallback>(recipient).OnUserJoined(member);
            rejected.Record(status);
        }
        Report(rejected, nameof(UserJoined));
    }

    public void UserLeft(IReadOnlyList<GameSessionKey> recipients, string name)
    {
        var left = new ChatUserLeft { Name = name };
        var rejected = new Rejections();
        foreach (var recipient in recipients)
        {
            var status = _notifications.ForSession<ILoginCallback>(recipient).OnUserLeft(left);
            rejected.Record(status);
        }
        Report(rejected, nameof(UserLeft));
    }

    public void Message(IReadOnlyList<GameSessionKey> recipients, ChatMessage message)
    {
        var rejected = new Rejections();
        foreach (var recipient in recipients)
        {
            var status = _notifications.ForSession<IChatCallback>(recipient).OnMessageReceived(message);
            rejected.Record(status);
        }
        Report(rejected, nameof(Message), message.RoomSequence);
    }

    // One report per room change. Neither a slow observer nor a diagnostic
    // failure should stop fan-out or suggest retrying a committed message.
    private void Report(Rejections rejected, string kind, long? sequence = null)
    {
        if (rejected.Busy == 0 && rejected.Failed == 0) return;
        try
        {
            _logger.LogWarning(
                "Chat admission rejected for {EventKind} at room sequence {RoomSequence}. Backpressure={Busy} other={Failed}. Clients reconcile from room state.",
                kind, sequence, rejected.Busy, rejected.Failed);
        }
        catch (Exception) { /* Admission has already finished for every recipient. */ }
    }

    private struct Rejections
    {
        public int Busy;
        public int Failed;

        public void Record(ClientNotificationStatus status)
        {
            if (status == ClientNotificationStatus.Backpressure) Busy++;
            else if (status != ClientNotificationStatus.Accepted) Failed++;
        }
    }
}
