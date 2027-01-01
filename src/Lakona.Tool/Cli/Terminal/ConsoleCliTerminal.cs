internal sealed class ConsoleCliTerminal(CancellationToken cancellationToken = default) : ICliTerminal
{
    private volatile bool reading;
    public bool IsReading => reading;

    public bool IsInputRedirected => Console.IsInputRedirected;
    public bool IsOutputRedirected => Console.IsOutputRedirected;

    public string? ReadLine()
    {
        reading = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Console.ReadLine();
        }
        finally { reading = false; }
    }

    public void Write(string value)
    {
        Console.Write(value);
    }

    public void WriteLine(string value)
    {
        Console.WriteLine(value);
    }

    public void WriteErrorLine(string value)
    {
        Console.Error.WriteLine(value);
    }
}
