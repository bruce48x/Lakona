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
    var manifest = Path.Combine(client, "Assets", "packages.config");
    var packages = await (name switch
    {
        "Game.Unity.Agar" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket, LakonaTransport.Kcp], LakonaSerializer.MemoryPack, true, source),
        "Game.Unity.MMO" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket], LakonaSerializer.MemoryPack, true, source),
        "Rpc.Unity.Json.Websocket" => LakonaUnityPackages.ResolveAsync([LakonaTransport.WebSocket], LakonaSerializer.Json, false, source),
        "Rpc.Unity.MemoryPack.Kcp" => LakonaUnityPackages.ResolveAsync([LakonaTransport.Kcp], LakonaSerializer.MemoryPack, false, source),
        "Rpc.Unity.MemoryPack.Tcp" => LakonaUnityPackages.ResolveAsync([LakonaTransport.Tcp], LakonaSerializer.MemoryPack, false, source),
        _ => throw new ArgumentException($"Unknown Unity sample: {name}")
    });
    var content = packages.Manifest;
    var changed = File.ReadAllText(manifest).ReplaceLineEndings("\n") != content;
    if (changed && check)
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
        Environment = { ["DOTNET_ROLL_FORWARD"] = "Major" },
        ArgumentList = { "restore", stage }
    })!;
    if (!process.WaitForExit(180_000))
    {
        process.Kill(entireProcessTree: true);
        throw new TimeoutException($"NuGetForUnity timed out for {name}.");
    }
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"NuGetForUnity failed for {name}. See {stage}.");

    var restored = Path.Combine(stage, "Assets", "Packages");
    packages.Verify(restored);
    var cache = Path.Combine(client, "Assets", "Packages");
    var previous = Path.Combine(stage, "previous");
    if (Directory.Exists(cache)) Directory.Move(cache, previous);
    try
    {
        Directory.Move(restored, cache);
        if (changed) File.WriteAllText(manifest, content);
    }
    catch
    {
        if (Directory.Exists(cache)) Directory.Move(cache, restored);
        if (Directory.Exists(previous)) Directory.Move(previous, cache);
        throw;
    }

    Directory.Delete(stage, recursive: true);
    Console.WriteLine($"{name}: restored and verified {packages.Count} packages.");
}

return 0;
