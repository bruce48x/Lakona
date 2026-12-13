using Game.Rpc.Contracts;

namespace Samples.Server.Services;

public class PlayerService : IPlayerService
{
    private readonly IPlayerNotifications _notifications;
    private int _step;

    public PlayerService(IPlayerNotifications notifications)
    {
        _notifications = notifications;
    }

    public ValueTask<LoginReply> LoginAsync(LoginRequest req)
    {
        _notifications.OnNotify(new PlayerNotify
        {
#if MULTI_SERVICE
            Message = $"Welcome {req.Account}, player login accepted."
#else
            Message = $"Welcome {req.Account}, login request accepted."
#endif
        });

        // Example: accept any account, return a dummy token.
        // Replace with your own auth logic.
        return new ValueTask<LoginReply>(new LoginReply
        {
            Code = 0,
            Token = $"token-{req.Account}-{Guid.NewGuid():N}"
        });
    }

    public ValueTask<StepReply> IncrStep(StepRequest req)
    {
        _step++;
        _notifications.OnNotify(new PlayerNotify
        {
#if MULTI_SERVICE
            Message = $"Player step => {_step}"
#else
            Message = $"IncrStep => {_step}"
#endif
        });
        return new ValueTask<StepReply>(new StepReply
        {
            Step = _step
        });
    }
}
