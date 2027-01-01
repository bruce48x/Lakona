using System;
using System.Collections.Generic;
using Shared.Contracts.Chat;

namespace Client.Chat;

// This cursor describes what has been displayed, independent of reliable
// transport receipts. The scene serializes both sources on its main thread.
internal sealed class ChatHistory
{
    public long Sequence { get; private set; }

    public bool TryAdvance(long sequence)
    {
        if (sequence <= Sequence || sequence - Sequence != 1) return false;
        Sequence = sequence;
        return true;
    }

    public void Merge(IReadOnlyList<ChatMessage> messages, Action<string, string> display, Action<long>? missing)
    {
        foreach (var message in messages)
        {
            if (message.RoomSequence <= Sequence) continue;
            var skipped = message.RoomSequence - Sequence - 1;
            if (skipped > 0) missing?.Invoke(skipped);
            display(message.SenderName, message.Text);
            Sequence = message.RoomSequence;
        }
    }
}
