using System;
using System.Threading.Tasks;
using Godot;
using Shared.Contracts.Chat;
using Client.Login;

namespace Client.Chat
{
    public partial class ChatSession : Node
    {
        // The autoload owns the connection only between the two scenes.
        private (LoginClient Client, LoginReply Reply)? _pending;

        internal void Offer(LoginClient client, LoginReply reply)
        {
            if (_pending != null) throw new InvalidOperationException("A chat login is already pending.");
            _pending = (client, reply);
        }

        internal (LoginClient Client, LoginReply Reply)? Take()
        {
            var login = _pending;
            _pending = null;
            return login;
        }

        internal void Withdraw(LoginClient client)
        {
            if (ReferenceEquals(_pending?.Client, client)) _ = ReleaseAsync(Take()?.Client);
        }

        public override void _ExitTree() => _ = ReleaseAsync(Take()?.Client);

        internal static async Task ReleaseAsync(LoginClient? client)
        {
            if (client == null) return;
            try { await client.DisposeAsync(); }
            catch (Exception ex) { GD.PrintErr($"Chat cleanup failed: {ex}"); }
        }
    }
}
