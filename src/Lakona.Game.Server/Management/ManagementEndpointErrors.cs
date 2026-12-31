using Lakona.Game.Server.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Management;

internal static class ManagementEndpointErrors
{
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException and not BadHttpRequestException &&
                                      !context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
        {
            var correlationId = Guid.NewGuid().ToString("N");
            DiagnosticSink.Write(() => context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Lakona.Game.Management")
                .LogError(error, "Management endpoint failed. Correlation ID {CorrelationId}.", correlationId));

            const string message = "The management endpoint could not complete the request.";
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                error = message,
                diagnostic = new
                {
                    code = "MANAGEMENT_ENDPOINT_FAILED",
                    stage = "management",
                    message,
                    remediation = "Check the server logs using the correlation ID and verify status before retrying.",
                    correlationId
                }
            }, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
