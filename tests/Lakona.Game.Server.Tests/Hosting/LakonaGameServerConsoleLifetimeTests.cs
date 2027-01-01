using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed partial class BootstrapperLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_host_resolves_final_console_lifetime_options(bool overrideDefault)
    {
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort(), services =>
        {
            if (overrideDefault)
                services.PostConfigure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = false);
        });
        try
        {
            var options = host.Services.GetRequiredService<IOptions<ConsoleLifetimeOptions>>().Value;
            Assert.Equal(!overrideDefault, options.SuppressStatusMessages);
        }
        finally { await StopAndDisposeAsync(host); }
    }
}
