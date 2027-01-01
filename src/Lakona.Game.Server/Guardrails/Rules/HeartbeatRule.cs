using Lakona.Game.Server.Configuration;

namespace Lakona.Game.Server.Guardrails.Rules;

internal static class HeartbeatRule
{
    internal static IEnumerable<LakonaGameDiagnostic> Validate(LakonaGameRuntimeOptions runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var remaining = DateTimeOffset.MaxValue - DateTimeOffset.UtcNow;
        if (runtime.Heartbeat.Interval <= TimeSpan.Zero || runtime.Heartbeat.Interval > remaining)
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10090",
                LakonaGameDiagnosticSeverity.Error,
                "Lakona:Heartbeat:Interval must be greater than zero and fit a UTC deadline.",
                "Set Lakona:Heartbeat:Interval to a TimeSpan such as 00:00:15.");
        }

        if (runtime.Heartbeat.Timeout <= TimeSpan.Zero || runtime.Heartbeat.Timeout > remaining)
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10091",
                LakonaGameDiagnosticSeverity.Error,
                "Lakona:Heartbeat:Timeout must be greater than zero and fit a UTC deadline.",
                "Set Lakona:Heartbeat:Timeout to a TimeSpan such as 00:00:45.");
        }

        if (runtime.Sessions.ResumeWindow <= TimeSpan.Zero || runtime.Sessions.ResumeWindow > remaining)
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10093",
                LakonaGameDiagnosticSeverity.Error,
                "Lakona:Sessions:ResumeWindowSeconds must be greater than zero and fit a UTC deadline.",
                "Set Lakona:Sessions:ResumeWindowSeconds to a positive duration such as 60.");
        }

        if (runtime.Heartbeat.Interval > TimeSpan.Zero
            && runtime.Heartbeat.Timeout > TimeSpan.Zero
            && runtime.Heartbeat.Timeout < runtime.Heartbeat.Interval)
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10092",
                LakonaGameDiagnosticSeverity.Error,
                "Lakona:Heartbeat:Timeout must not be shorter than Lakona:Heartbeat:Interval.",
                "Increase Lakona:Heartbeat:Timeout or reduce Lakona:Heartbeat:Interval.");
        }
    }
}
