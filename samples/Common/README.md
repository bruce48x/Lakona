# Unity sample dependencies

Keep the checkout intact. The five Unity projects load local UPM packages from this directory and their own `Shared` folders. Install .NET 10, PowerShell 7 and Unity 2022.3 LTS. Pull Git LFS assets as usual.

## First run

Close the sample editors and run this from the repository root.

```powershell
pwsh -NoProfile -File scripts/unity/restore-samples.ps1
```

Open the desired `samples/<name>/Client` in Unity. To prepare only one sample, append `-Sample Rpc.Unity.MemoryPack.Kcp` or the corresponding directory name. The first restore needs NuGet access. Unity also uses its configured package registries.

The script packs the current Lakona libraries, installs the matching NuGetForUnity CLI locally, resolves dependencies for .NET Standard 2.1, updates `Client/Assets/packages.config` and verifies a fresh restore before replacing the cache. Use `-PackageSource <folder>` for an existing local feed. With published versions, NuGetForUnity can also restore from the checked-in manifests when opening the editor. Use the script for unpublished changes.

## Updating dependencies

Run the same command after changing a package version or switching branches. Commit the changed manifests with the corresponding source version. Use `-Check` to fail on a stale manifest instead of rewriting it. The script only replaces `Client/Assets/Packages`, which contains disposable NuGet files. Keep Unity's separate `Client/Packages` files in Git. Both modes recheck the tracked manifest before swapping caches. If it changed, review the edit and rerun the command.

The project generator and these samples share the package catalog, SDK resolver, archive staging and validation. Tool and Hub projects still include the complete restored dependency snapshot.

## Shared code

- [UnityEditor](UnityEditor) configures DLL import settings for all five samples.
- [RpcPlayer](RpcPlayer) contains the player contract, numeric IDs and EditMode transport tests. Its assembly reference compiles the contract into each project's `Game.Rpc.Contracts`.
- [RpcMemoryPack](RpcMemoryPack) supplies the versioned player DTOs for TCP and KCP. WebSocket keeps plain JSON DTOs. Inventory and quest contracts stay in the TCP sample.
- [Server](Server) supplies the connection-scoped player service for all three RPC servers.

Run [the Unity tests](../../docs/contributing/testing.md) with `pwsh -File scripts/unity/test-samples.ps1` to verify clean imports and runtime behavior.
