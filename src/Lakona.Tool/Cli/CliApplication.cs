using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Commands;
using Lakona.Tool.Cli.Commands.Hotfix;
using Lakona.Tool.Cli.Commands.Server;
using Lakona.Tool.Cli.Options;
using Lakona.Tool.Hotfix;

internal sealed class CliApplication
{
    private readonly ToolText text;
    private readonly ICliTerminal terminal;

    public CliApplication(ToolText? text = null, ICliTerminal? terminal = null)
    {
        this.text = text ?? ToolText.Current;
        this.terminal = terminal ?? new ConsoleCliTerminal();
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintHelp();
                return 0;
            }

            if (IsNestedHelpRequest(args))
            {
                PrintHelp();
                return 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return args[0] switch
            {
                "help" or "--help" or "-h" => HelpResult(),
                "version" or "--version" => VersionResult(),
                "new" or "init" => await CreateNewProjectCommand().RunAsync(args.Skip(1).ToArray(), cancellationToken).ConfigureAwait(false),
                "client" => await new ClientCommand(text, terminal).RunAsync(args[1..], Environment.CurrentDirectory, cancellationToken).ConfigureAwait(false),
                "run" => await new RunProjectCommand(text).RunAsync(args[1..], Environment.CurrentDirectory).ConfigureAwait(false),
                "hotfix" => await new HotfixCommand(terminal).RunAsync(args.Skip(1).ToArray(), cancellationToken).ConfigureAwait(false),
                "server" => await new ServerCommand(terminal).RunAsync(args.Skip(1).ToArray(), cancellationToken).ConfigureAwait(false),
                _ => UnknownCommand(args[0])
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            terminal.WriteErrorLine("Canceled.");
            return 130;
        }
        catch (Exception ex) when (ex is LakonaProjectCreationException or IOException or UnauthorizedAccessException
            or InvalidDataException or System.Xml.XmlException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception ||
            (args is ["server", "pack", ..] or ["hotfix", "pack" or "install", ..] &&
             ex is InvalidOperationException or ArgumentException or FormatException))
        {
            terminal.WriteErrorLine($"{text.ErrorPrefix} ({string.Join(" ", args.Take(args[0] is "server" or "hotfix" ? 2 : 1))}): {ex.Message}");
            return 1;
        }
        catch (HotfixAdminRequestException ex)
        {
            terminal.WriteErrorLine($"{text.ErrorPrefix}: {ex.Message}");
            return 1;
        }
        catch (CliUsageException ex)
        {
            terminal.WriteErrorLine($"{text.ErrorPrefix}: {ex.Message}");
            terminal.WriteErrorLine(text.RunHelpForUsage);
            return 1;
        }
    }

    private int HelpResult()
    {
        PrintHelp();
        return 0;
    }

    private int VersionResult()
    {
        terminal.WriteLine(ToolVersion.Current);
        return 0;
    }

    private int UnknownCommand(string command)
    {
        terminal.WriteErrorLine(text.UnknownCommand(command));
        terminal.WriteErrorLine("");
        PrintHelp();
        return 1;
    }

    private NewProjectCommand CreateNewProjectCommand()
    {
        return new NewProjectCommand(
            new NewProjectPrompter(text, terminal),
            new LakonaProjectCreator(),
            text,
            terminal);
    }

    private void PrintHelp()
    {
        terminal.WriteLine(text.HelpText(ToolVersion.Current));
    }

    private static bool IsNestedHelpRequest(string[] args)
    {
        return args.Length > 1 &&
            (args[1] == "help" || args.Skip(1).Any(static argument => argument is "--help" or "-h"));
    }

}
