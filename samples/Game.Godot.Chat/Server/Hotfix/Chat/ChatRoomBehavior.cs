using System;
using System.Linq;
using Server.App.Chat;
using Shared.Contracts.Chat;
using Lakona.Game.Server.Hotfix.Abstractions;

namespace Server.Hotfix.Chat
{
    [HotfixBehaviorOf(typeof(ChatRoomActor))]
    internal sealed partial class ChatRoomBehavior
    {
        public ValueTask<ChatRoomLoginResult> LoginAsync(
            ChatRoomActor self,
            ChatRoomLoginRequest request)
        {
            self.Members[request.Session] = new ChatRoomMember(request.PlayerName);

            return new ValueTask<ChatRoomLoginResult>(new ChatRoomLoginResult
            {
                Reply = new LoginReply
                {
                    Members = self.Members.Values.Select(value => new ChatMember { Name = value.Name }).ToList(),
                    RecentMessages = self.RecentMessages.ToList()
                },
                Recipients = self.Members.Keys.ToArray()
            });
        }

        public ValueTask<ChatRoomSendResult> SendAsync(
            ChatRoomActor self,
            ChatRoomSendRequest request)
        {
            if (!self.Members.TryGetValue(request.Session, out var entry))
            {
                throw new InvalidOperationException("Chat send requires room membership.");
            }

            var msg = new ChatMessage
            {
                RoomSequence = checked(self.LastMessageSequence + 1),
                SenderName = entry.Name,
                Text = request.Text,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };

            self.RecentMessages.Enqueue(msg);
            self.LastMessageSequence = msg.RoomSequence;
            while (self.RecentMessages.Count > ChatRoomActor.MaxRecentMessages)
            {
                self.RecentMessages.Dequeue();
            }

            return new ValueTask<ChatRoomSendResult>(new ChatRoomSendResult
            {
                Message = msg,
                Recipients = self.Members.Keys.ToArray()
            });
        }

        public ValueTask<ChatRoomUpdate> ReadAsync(ChatRoomActor self, ChatRoomReadRequest request)
        {
            if (!self.Members.ContainsKey(request.Session))
                throw new InvalidOperationException("Chat history requires room membership.");
            if (request.AfterSequence < 0 || request.AfterSequence > self.LastMessageSequence)
                throw new ArgumentOutOfRangeException(nameof(request.AfterSequence));

            return new(new ChatRoomUpdate
            {
                MemberCount = self.Members.Count,
                Messages = self.RecentMessages.Where(message => message.RoomSequence > request.AfterSequence).ToList()
            });
        }

        public ValueTask<ChatRoomLeaveResult> LeaveAsync(
            ChatRoomActor self,
            ChatRoomLeaveRequest request)
        {
            if (!self.Members.Remove(request.Session, out var entry))
            {
                return new(new ChatRoomLeaveResult());
            }

            return new ValueTask<ChatRoomLeaveResult>(new ChatRoomLeaveResult
            {
                Name = entry.Name,
                Recipients = self.Members.Keys.ToArray()
            });
        }
    }
}
