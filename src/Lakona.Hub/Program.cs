using Avalonia;
using Lakona.Hub.Updates;
namespace Lakona.Hub;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (WindowsUpdateWorker.TryParse(args, out var updateWorkerRequest))
        {
            Environment.ExitCode = WindowsUpdateWorker.RunAsync(
                    updateWorkerRequest!,
                    new SystemHubUpdateProcessFactory(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            return;
        }

        var applicationArgs = HubAotSmokeTest.Capture(HubStartupConfirmation.Capture(args));
        if (HubStartupConfirmation.StartRecovery()) return;
        HubSingleInstance? singleInstance = null;
        if (!HubAotSmokeTest.IsRequested)
        {
            singleInstance = HubSingleInstance.Acquire();
            if (!singleInstance.IsPrimary)
            {
                if (!singleInstance.NotifyPrimary())
                {
                    System.Diagnostics.Trace.TraceWarning("Lakona Hub could not activate the existing instance.");
                }

                singleInstance.Dispose();
                return;
            }
        }

        App.SingleInstance = singleInstance;
        try
        {
            HubCrashReporter.Start(registerHandlers: !HubAotSmokeTest.IsRequested);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError($"Lakona Hub crash reporting could not start: {ex.Message}");
        }
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(applicationArgs);
        }
        finally
        {
            App.SingleInstance = null;
            HubCrashReporter.CompleteSession();
            singleInstance?.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
        if (OperatingSystem.IsLinux() &&
            (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
             !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_SOCKET")) ||
             string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)))
        {
            builder.With(new WaylandPlatformOptions { AppId = "dev.lakona.hub" })
                .UseWaylandWithFallback();
        }

        return builder;
    }
}
