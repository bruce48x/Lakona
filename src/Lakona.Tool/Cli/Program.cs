if (CliProgramBrandPolicy.ShouldPrintBanner(args))
    LakonaBrand.Print();

var text = ToolText.Current;
using var stop = new CancellationTokenSource();
var cooperative = args is ["new" or "init", ..] or ["client", "add" or "generate", ..]
    or ["server" or "hotfix", "pack", ..];
var terminal = new ConsoleCliTerminal(stop.Token);
var interrupted = 0;
void Interrupt(object? sender, ConsoleCancelEventArgs signal)
{
    // No work has started at a prompt. Allow the terminal to interrupt a blocking read.
    if (terminal.IsReading) return;
    // A second signal keeps the terminal's normal forced termination behavior.
    if (Interlocked.Exchange(ref interrupted, 1) != 0) return;
    signal.Cancel = true;
    stop.Cancel();
}

if (cooperative) Console.CancelKeyPress += Interrupt;
try
{
    Environment.ExitCode = await new CliApplication(text, terminal).RunAsync(args, stop.Token).ConfigureAwait(false);
}
finally
{
    if (cooperative) Console.CancelKeyPress -= Interrupt;
}

internal static class CliProgramBrandPolicy
{
    public static bool ShouldPrintBanner(string[] args)
    {
        if (args.Length == 0)
            return false;

        if (args.Length > 1 &&
            (args[1] == "help" || args.Skip(1).Any(static argument => argument is "--help" or "-h")))
        {
            return false;
        }

        return args[0] is not ("run" or "help" or "--help" or "-h" or "version" or "--version");
    }
}
