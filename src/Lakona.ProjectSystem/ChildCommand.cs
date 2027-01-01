using System.Diagnostics;

namespace Lakona.ProjectSystem;

internal static class ChildCommand
{
    // The caller owns Process disposal. Readers live until EOF, including during cancellation.
    public static async Task<(string Output, string Error)> CaptureAsync(Process process, CancellationToken token)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var readers = Task.WhenAll(output, error);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (Exception cleanup) { errors.Add(cleanup); }

            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            try { await readers.ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            if (errors.Count > 1) throw new AggregateException("Command failed and could not be cleaned up.", errors);
            throw;
        }

        await readers.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
