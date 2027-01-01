using Lakona.Game.Server.Sessions;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class GameSessionEstablishedAcknowledgementsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_and_acknowledgement_have_one_winner_and_do_not_revoke_the_next_wait(bool ackFirst)
    {
        var acknowledgements = new GameSessionEstablishedAcknowledgements();
        using var lifetime = new CancellationTokenSource();
        var wait = acknowledgements.WaitAsync("connection", lifetime.Token).AsTask();
        if (ackFirst)
        {
            Assert.True(acknowledgements.Acknowledge("connection"));
            acknowledgements.Cancel("connection");
            await wait;
        }
        else
        {
            acknowledgements.Cancel("connection");
            Assert.False(acknowledgements.Acknowledge("connection"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }
        var next = acknowledgements.WaitAsync("connection", TestContext.Current.CancellationToken).AsTask();
        lifetime.Cancel();
        Assert.True(acknowledgements.Acknowledge("connection"));
        await next;
    }

    [Fact]
    public async Task Wait_does_not_complete_until_the_connection_acknowledges()
    {
        var acknowledgements = new GameSessionEstablishedAcknowledgements();

        var wait = acknowledgements.WaitAsync("connection-a", TestContext.Current.CancellationToken).AsTask();
        Assert.False(wait.IsCompleted);

        Assert.True(acknowledgements.Acknowledge("connection-a"));
        await wait;
    }

    [Fact]
    public async Task Canceled_wait_is_removed_and_cannot_be_acknowledged_later()
    {
        var acknowledgements = new GameSessionEstablishedAcknowledgements();
        using var cancellation = new CancellationTokenSource();
        var wait = acknowledgements.WaitAsync("connection-a", cancellation.Token).AsTask();

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(acknowledgements.Acknowledge("connection-a"));
    }
}
