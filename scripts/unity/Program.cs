using System.Diagnostics;
using Lakona.ProjectSystem;

if (args.Length < 5 || args[3] is not ("check" or "update"))
{
    Console.Error.WriteLine("Run scripts/unity/restore-samples.ps1 to prepare one or more Unity clients.");
    return 1;
}

var root = args[0];
var source = args[1];
var cli = args[2];
var check = args[3] == "check";
foreach (var name in args.Skip(4))
{
    var client = Path.Combine(root, name, "Client");
    var plan = new LakonaUnityRestorePlan(client);
    var packages = await (name switch
    {
        "Game.Unity.Agar" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket, LakonaTransport.Kcp], LakonaSerializer.MemoryPack, true, source),
        "Game.Unity.MMO" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket], LakonaSerializer.MemoryPack, true, source),
        "Rpc.Unity.Json.Websocket" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket], LakonaSerializer.Json, false, source),
        "Rpc.Unity.MemoryPack.Kcp" => LakonaUnityPackages.ResolveAsync([LakonaTransport.Kcp], LakonaSerializer.MemoryPack, false, source),
        "Rpc.Unity.MemoryPack.Tcp" => LakonaUnityPackages.ResolveAsync([LakonaTransport.Tcp], LakonaSerializer.MemoryPack, false, source),
        _ => throw new ArgumentException($"Unknown Unity sample: {name}")
    });
    if (!plan.IsCurrent(packages.Manifest) && check)
    {
        Console.Error.WriteLine($"{name}: packages.config is stale. Run scripts/unity/restore-samples.ps1.");
        return 1;
    }

    // Restore into an empty project so a partial install or a stale DLL cannot satisfy the check.
    var stage = Directory.CreateDirectory(Path.Combine(root, "..", ".tmp", "nuget", Guid.NewGuid().ToString("N")[..12])).FullName;
    Directory.CreateDirectory(Path.Combine(stage, "Assets"));
    Directory.CreateDirectory(Path.Combine(stage, "ProjectSettings"));
    foreach (var file in new[] { "Assets/NuGet.config", "ProjectSettings/ProjectVersion.txt", "ProjectSettings/ProjectSettings.asset" })
        File.Copy(Path.Combine(client, file), Path.Combine(stage, file));
    packages.StageForRestore(stage);
    using var process = Process.Start(new ProcessStartInfo(cli)
    {
        UseShellExecute = false,
        WorkingDirectory = stage,
        // NuGetForUnity 4.5 targets an older runtime. Use the installed SDK runtime on clean CI machines.
        Environment =
        {
            ["DOTNET_ROLL_FORWARD"] = "Major",
            ["NuGetCachePath"] = Path.Combine(stage, "nuget-cache")
        },
        ArgumentList = { "restore", stage }
    })!;
    if (!process.WaitForExit(180_000))
    {
        process.Kill(entireProcessTree: true);
        throw new TimeoutException($"NuGetForUnity timed out for {name}.");
    }
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"NuGetForUnity failed for {name}. See {stage}.");

    var warning = plan.Publish(packages, stage, check);
    if (warning != null) Console.Error.WriteLine(warning);
    try { Directory.Delete(stage, recursive: true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"{name}: restored. Clean up {stage}. {error.Message}");
    }
    Console.WriteLine($"{name}: restored and verified {packages.Count} packages.");
}

return 0;
