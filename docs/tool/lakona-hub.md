# Lakona Hub

Lakona Hub creates, opens, and packages Lakona projects on Windows, macOS,
and Linux. You can start with a guided form and keep working in an editor
or terminal. Hub infers the project's layout and dependencies
from the files in your checkout. Its local index is optional.

| Task | What changes |
| --- | --- |
| [Create a project](#guided-project-creation) | Hub publishes a new project directory with Shared, Server, Client, and project-scoped Agent Skills. |
| [Import or inspect](#import-and-open-projects) | Hub reads existing files and remembers the path in your user settings. |
| [Add a client](#add-a-client-or-regenerate-the-web-sdk) | Review a new folder, any required Shared metadata, and optional server listener changes before publication. |
| [Regenerate a Web SDK](#add-a-client-or-regenerate-the-web-sdk) | The selected Web folders receive `lakona.js` and `lakona.d.ts`. |
| [Package the server or Hotfix](#project-packaging) | A valid BuildTag edit saves immediately. Packaging runs the project build and writes an archive. |
| [Update Hub](#release-and-update-contract) | The application and managed SDK have separate update paths. Neither updates a project's dependencies. |

## Guided Project Creation

### SDK Selection

Hub is self-contained. It can start without a globally installed SDK.
Packaging, Web generation, and Unity or Tuanjie dependency resolution use
a compatible .NET 10 SDK. Check **Settings** for the selected installation.

1. Hub checks its managed SDK first, then compatible stable .NET 10 SDKs
   available through `dotnet` and standard system installation locations.
   A missing executable skips that candidate. Cancellation stops discovery.
   Other process-start failures remain errors.
2. If none qualifies, Hub shows the source and destination and asks for
   consent before downloading the pinned SDK from Microsoft's official
   release service. It selects the version and platform from the .NET
   release metadata and accepts only `.zip` or `.tar.gz` archives. If the
   release offers only installers, selection fails before download.
3. Hub downloads via HTTPS, verifies SHA-512 against the metadata, extracts
   to a temporary directory, checks the version, and atomically activates
   the SDK in per-user application data. A failure leaves the previous
   version usable. Installation requires no administrator access and
   leaves the system `PATH` and global SDK installations alone.

To follow the [first-project tutorial](../../blog/content/posts/getting-started.md)
in a terminal, ensure `dotnet` is on `PATH` and `dotnet --list-sdks` shows
a `10.0.xxx` SDK. An IDE needs its own compatible system SDK selection.
Hub does not configure it to use the private SDK. A runtime alone cannot
build the server.

### Client and Server Choices

Enter a project name and output location. Hub shows the final path and
validation result while you choose the client, transport, serializer,
and cluster Membership provider. A fresh form defaults to Unity 2022,
KCP, MemoryPack, OpenUPM, and in-memory Membership. Hub saves the draft
in user settings.

| Selection | Effect |
| --- | --- |
| Unity or Tuanjie | The form offers the applicable engine versions and shows the NuGetForUnity source. ProjectSystem uses embedded NuGetForUnity for Tuanjie. |
| Godot | The form offers the supported Godot version and hides NuGetForUnity. |
| Console or Web | Engine version is disabled and NuGetForUnity is hidden. |
| [Web](web-client.md) | WebSocket and JSON are fixed. Switching away restores the previous transport and serializer. |
| PostgreSQL, Redis, or MySQL | The generated server includes the matching Membership adapter and connection settings. Hub has no deployment profile selector. |

Hub passes the selected SDK and editor paths to ProjectSystem. For Unity
and Tuanjie the editor must match the major/minor version stream. Patch
releases in the stream are accepted. The generated `ProjectVersion.txt`
records the exact version and revision used to restore dependencies.
An unavailable editor or incomplete restore prevents publication.

The progress dialog follows the [generation pipeline](generation-architecture.md#pipeline)
through preparation, client dependency restore when needed, project
staging, Web SDK export when applicable, Git initialization, and completion.
A Git warning after publication leaves the project in place. Review the
[Git result](default-experience.md#git-and-generated-files) in that directory.

### Creation Failures

On creation failure the progress dialog switches to a persistent summary with
two actions. **Copy diagnostics** copies the environment, generation options,
failed stage, exception and available process output. The button confirms the
copy in place for two seconds. **Report to developer** opens an editable GitHub
Issue draft in the default browser. Its URL includes a structured summary, error
code and relevant Lakona frame when available. It omits the project name,
directory and raw logs. The user decides whether to submit on GitHub.
Neither action dismisses the dialog. Close or Escape returns to the populated
form so the user can adjust it or try again.

Hub masks paths, URLs and common credential fields in the diagnostic text and
keeps up to 262,144 characters of exception details, retaining both ends of long
output. It saves the same text as UTF-8 under the per-user Hub logs directory
(`creation-*.log`, latest 20, independent of packaging logs). Failure to write
a log does not prevent copying or reporting.

## Import and Open Projects

Import and inspection are read-only. Hub neither evaluates MSBuild nor
loads project assemblies, restores packages, or runs project code during
inspection. It adds no `.lakona/project.json`, hidden directory, identity
marker, or `.gitignore` entries for bookkeeping.

The inspector checks `Shared/`, `Server/`, and `Client/` first, then scans
immediate subdirectories for renamed roots. It reads the Shared, App,
and Hotfix project structure, literal Lakona package references, and
client markers.

| Client | Identification | Open with |
| --- | --- | --- |
| Unity or Tuanjie | `ProjectVersion.txt` | An editor matching that client and version |
| Godot | `project.godot` | The matching Godot editor |
| Console | `Client.csproj` | The global server editor |
| Web | `Client/index.html` or a recognized renamed Web folder | The global server editor |

Renamed Web peers need `index.html` and a Lakona connection module,
generated declarations, template marker, or recognizable browser entry
point. The single-client fallback also accepts `index.html` with `main.js`.
Recognition alone never authorizes overwriting SDK files.

Each project has one row. **Open** launches a single client directly.
With several clients it lists their directories and matched editors,
placing the last opened client first. Entries without a compatible editor
are disabled. **Open server** and **Package** stay on the row.

**More** lets you add a client, regenerate a Web SDK when Web clients are
present, open the project folder, or remove the local list entry. Removing
an entry leaves the project on disk. If the path becomes stale after a
move, remove that entry and import the project at its new location.

### Add a Client or Regenerate the Web SDK

Choose **More → Add client**, select an engine and destination, and
review the preview. Adding a server listener requires explicit opt-in.
Canceling before publication leaves the project intact. Hub follows the
same [client addition rules](default-experience.md#add-a-client-to-an-existing-project)
as Tool and refreshes the row after publication.

Creating or adding a Web client generates the SDK before publishing the
directory. Choose **More → Regenerate Web SDK** for all Web clients or
one folder. The preview fixes the target list. Edited files and files
without a generation checksum require a single selection and explicit
overwrite approval. Opening an editor or inspecting the project never
triggers [SDK generation](web-client.md#regenerate-the-web-sdk).

## Project Packaging

Choose **Package** beside **Open server**. The dialog uses the inspected
server directory for `BuildTag.props`, both project paths, and the default
output path. This works for renamed server roots as well. An unresolved
directory blocks saving and packaging. Hub must never create a fallback
`Server/` directory. The ProjectSystem project-root save API and CLI
defaults retain their standard-layout behavior.

**Each valid BuildTag edit saves immediately**, even before packaging.
ProjectSystem preserves the XML declaration if present. Invalid input
leaves the last saved value intact. Invalid input, a failed save, or a
tag that no longer matches the file disables packaging. The field is
locked during a build. Package versions are assigned automatically.

| Choice | Options |
| --- | --- |
| Artifact | Complete self-contained server or standalone managed Hotfix for the stable server BuildTag |
| Configuration | `Release` or `Debug` |
| Runtime for a complete server | `linux-x64`, `linux-arm64`, `win-x64`, or `win-arm64`. A Hotfix package has no runtime selector. |
| Destination | `Build` under the inspected server directory (`Server/Build` by default). Type a path or use the folder picker. |

Packaging runs MSBuild targets supplied by the project. It requires an
explicit action and runs as the current non-elevated user. Hub passes
the exact selected SDK executable, even when it is outside `PATH`.
Hub and Tool share `ILakonaProjectPackager`. Keep publishing, manifests,
checksums, and archives in ProjectSystem. Its child processes open no
extra console window.

- **Success.** Once the backend delivers the archive, a
  completion notification or folder-launch failure cannot undo that delivery.
  ProjectSystem exposes synchronous completion observer errors through
  `LakonaPackageResult.CompletionNotice`.
  Hub keeps the success message and archive path, shows any folder error beside
  the result, and lets **Open artifact folder** retry without rebuilding.
  See [Packaging and Deployment](../deployment.md) for
  artifact identity, production configuration, and rollout. Upload and
  multi-node activation are external operations.
- **Cancellation.** Progress belongs to the active dialog. Closing Hub
  requests cancellation. The operation releases its cancellation source
  on completion. Late progress and results cannot update the closed form
  or launch a folder.
- **Failure.** The dialog keeps its actions visible and shows a one-line
  summary. Hub decodes redirected `dotnet` output as UTF-8 and writes the
  full exception and build output to a UTF-8 log in per-user application
  data. Open its folder from the failure action. Hub keeps the latest
  20 packaging failure logs separately from creation logs.

## Editors and Settings

Settings groups general preferences and development tools in two compact
sets of aligned rows. Use it to change language and appearance, inspect
the .NET SDK, select a server editor, and refresh tool detection. Keep
each installation's path and actions together in its row.

### Choose an Editor

The server editor applies to every project, including its Console and
Web clients. Hub tries Rider, Visual Studio, VS Code, then a manually
registered generic IDE. Unity, Tuanjie, and Godot clients use a compatible
editor for the inspected client kind and version. Unity Hub and Tuanjie
Hub provide environment information. Only the actual editors open
engine projects.

The development-tool list also accepts manually selected executables. Known
Unity, Godot, and IDE executables retain their project-launch behavior, while an
otherwise unknown executable is treated as a generic server IDE. Multiple
manual installations of the same kind are allowed and can be removed
independently. Manual registrations are stored only in Hub's per-user
application data, take precedence over identical automatic candidates, and
never change editor settings, the system environment, or project content.

### Local Editor Discovery

Hub searches standard installation locations, `PATH`, and Windows
application registration for Rider, Visual Studio, VS Code, Unity Hub,
Tuanjie Hub, their editors, and Godot. Settings lists each detected
installation. Tuanjie appears only when detected or manually registered.
Its installation folder names expose the upstream Unity compatibility
version. Hub resolves the product version through Tuanjie Hub's
`versionMapping.json` and falls back to the compatibility version if the
mapping is unavailable.

On Windows, Hub also recognizes portable `Godot*` folders at the root of
a fixed drive. It checks for `Godot*.exe` directly inside
`%LOCALAPPDATA%\Godot*` and `GODOT_HOME`, including versioned Mono builds.
It skips the `_console.exe` launcher when the corresponding editor exists.

On Linux, Hub checks execute permission and uses case-sensitive paths. It
discovers VS Code (`code`), Unity and Tuanjie Hubs and Editors, Godot, and Rider
on `PATH`. It also checks the VS Code Snap launcher, the Hub-managed editor
directories, `UNITY_HOME`, `TUANJIE_HOME`, and `GODOT_HOME`. Official Godot
Linux binaries, including the versioned .NET download, can be registered
directly. Symlinks to the same Unity Hub installation produce one entry.

Rider discovery accepts both `bin/rider.sh` and `bin/rider` under `RIDER_HOME`,
in installations directly under `/opt`, and in the default JetBrains Toolbox
apps directory. For Rider (`com.jetbrains.Rider`) in a user or system Flatpak
installation, automatic discovery and manual registration use the active
deployment's stable path. Hub opens projects with `flatpak run` in the selected
installation scope, including after a Hub restart or a Flatpak update.

### Language and Appearance

Hub and Tool share culture detection. `zh-Hant`, `zh-TW`, `zh-HK`,
`zh-MO`, and `zh-CHT` select Traditional Chinese. Other Chinese cultures
select Simplified Chinese. All other cultures select English. Switch
languages immediately without changing the operating-system language.
UI model tests must call `HubLocalization.SetLanguage` explicitly.

Replacing localized ComboBox choices may transiently clear Avalonia's selected
item. Project-creation state must preserve its last valid selections during
that binding transition, and persistence must only capture a complete draft.

Dark, light, and follow-system choices apply immediately and persist.
The follow-system option uses Avalonia's default theme variant to track
operating-system changes.

## Local Data and Diagnostics

Hub stores its index, preferences, recent activity, and disposable tool
cache in the operating system's per-user application-data directory.
A project remains buildable without Hub's index or settings.

### Project Index and Settings

Hub records when each project was added separately from when it was
last opened. Sort by most recent opening, falling back to the added
time for projects never opened. This puts new imports near the top
without claiming someone opened them.

The minute timer refreshes relative-time labels in place. Display-only
time and language notifications must never rebuild the project collection
or save settings. Opening a project updates the timestamp, resorts the
list, and schedules persistence.

The versioned settings document stores registered projects, the last
selected client, global server editor, language, appearance, creation
draft, current page, window placement, last successful update check, and
a disposable cache of detected tools. Show the cache immediately and
refresh from the machine on startup. Manual registrations remain
authoritative in their separate settings document.

Debounce changes and serialize background and immediate saves. A canceled
save rechecks cancellation after obtaining write access. An immediate
save writes the latest UI snapshot after any in-flight writer. Disposal
cancels pending saves and waits for disk I/O without waiting for a
continuation on the closing UI thread. Atomic file replacement preserves
file integrity. Serialized writes preserve order.

### Crash Recovery and Reporting

Hub also keeps a small crash-recovery document and active-session marker in its
per-user application-data directory. Fatal UI or process exceptions record the
Hub version, operating-system description, process architecture, last known
operation, exception message, and bounded exception stack trace. User-profile,
application-data, and temporary-directory paths are replaced with placeholders
before the report is written. A normal shutdown removes the session marker.

On the next launch after a recorded crash, Hub asks whether the user wants to
report the problem only when the persisted report contains a non-empty exception
stack trace. Reports without diagnostic frames and incomplete-session markers
alone never trigger the feedback prompt. Confirmation opens a standardized,
prefilled GitHub Issue in the default browser. Hub stores no GitHub
token. The user can review, edit, or abandon the report before GitHub submission.

## Desktop Architecture

Hub is an Avalonia desktop adapter on .NET 10. Release builds use
NativeAOT. `Lakona.ProjectSystem` owns inspection, creation, plan
execution, client addition, Web SDK export, and packaging. It returns typed
descriptions, plans, progress, and results while keeping UI, renderers,
XML edits, and process details out of the public interface.

Both Hub and `Lakona.Tool` call `ILakonaProjectCreator` through
`LakonaProjectCreator`. Keep a single generator and packager. Hub must
never depend on spawning `lakona-tool` to implement those operations.

| Component | Owns |
| --- | --- |
| `MainWindow` | Avalonia composition, navigation, overlays, and window lifetime |
| `HubEnvironmentWorkflow` | Local tool detection and registration, server editor selection, and SDK inspection and installation |
| `HubUpdateWorkflow` | Check freshness, window activation checks, installation progress, and the persisted update snapshot |
| Creation and packaging forms | Their inputs, validation, active operations, and results |

Keep asynchronous state and new policy in the workflow that owns it.
Avoid a universal window view model, duplicate state in `MainWindow`,
or speculative single-implementation workflow interfaces.

### Product Scope

Hub V1 manages local projects and development tools. It excludes general
restore, build, run, stop, and log supervision, automatic project migration,
remote deployment, and [Skill management for existing projects](agent-skills.md#existing-projects).
Game discovery, installation, launching, patching, distribution, accounts,
commerce, and publishing are also outside V1. Keep placeholder navigation,
storage, protocols, and modules for these features out of Hub.

### Window Lifetime

Only one desktop instance runs per user. A second process asks the
running instance to restore and focus its window, waits up to two seconds
for acknowledgement, then exits. The local activation channel acknowledges
after dispatching the handler. The instance lock and channel use local
operating-system resources and leave the project untouched.

The desktop window is user-resizable even though Hub draws its own frame. Its
minimum supported size is 1000 by 800 logical pixels. Hub restores its last
normal size and maximized state on launch, and restores its last position when
the windowing backend supports setting it. In a Linux Wayland session, Hub
prefers Avalonia's native Wayland backend to follow the scale of the display
showing the window. The compositor manages window placement on Wayland. Hub
uses X11 in X11 sessions and falls back to it when Wayland cannot initialize.
In normal window mode, that frame uses a black edge in light appearance and
the established yellow edge in dark appearance. Its emphasis
tracks activation, follows the complete rounded outline, and uses a soft
exterior shadow that separates Hub from the desktop. Maximized windows remove
the edge, shadow, outer inset, and corner radius so content remains flush with
the screen boundary. Hub remains fully borderless so native glass margins never
surround the rounded application frame. Minimizing enters the platform
minimized state immediately on every supported desktop platform. Closing
immediately runs the normal shutdown cleanup, whether requested by the custom
close button or a platform gesture such as Alt+F4.

### Cross-Platform Visual Contract

Preserve visual hierarchy, spacing, state emphasis, and interaction
feedback on Windows, macOS, and Linux. Native differences can serve
platform conventions, accessibility, or security. Keep information,
readability, interaction semantics, and visual quality consistent even
when a decorative effect is unavailable.

Start with public Avalonia controls, composition primitives, and supported
platform capabilities. If a design requires platform-specific interop,
undocumented hooks, duplicate rendering paths, or a fragile workaround,
stop before implementation and review the tradeoff. Cover the intended
result, affected platforms, fallback behavior, accessibility, performance,
validation cost, and long-term maintenance. Proceed only if every platform
keeps the same hierarchy, readability, interaction semantics, and intended
quality. Effects must stay within their intended surface.

#### Theme and Accessibility

Use neutral gray pages, white cards, and dark text in light appearance.
Primary actions use mango yellow (`#FFB824`) with warm yellow hover and
pressed fills. Selected items use pale yellow and black text. Use black
for accent text, meaningful icons, progress indicators, and accent borders.
Reserve the mango tint (`#FFD782`) and matching hover and pressed shades
for the selected sidebar item. Scope color and opacity overrides to the
active light theme, including when following the system. Preserve the
dark theme's established palette and control-state colors.

Enabled text must maintain at least 4.5:1 contrast against its surface, and
control boundaries and focus indicators at least 3:1 against the surrounding
surface. Hover, pressed, selected, and keyboard-focus states must preserve
those foreground/background pairings. Supporting text starts at 12 logical
pixels, and form hints and body copy use 13 and 14 pixels respectively. The
shared font stack includes Windows, macOS, and Linux CJK sans-serif families so
missing platform fonts do not silently degrade Chinese text into thin serif
fallbacks. Form hints wrap within their columns at the minimum window size.

## Release and Update Contract

### Version and Publication

[`src/Lakona.Hub/Lakona.Hub.csproj`](../../src/Lakona.Hub/Lakona.Hub.csproj)
owns the release `<Version>`. The [NuGet workflow](../../.github/workflows/publish-nuget.yml)
selects the jobs for a change to `main`. It calls the
[Hub workflow](../../.github/workflows/publish-hub.yml) only after NuGet
publication succeeds. A manual dispatch from `main` can request
`publish_hub`, which also selects the NuGet job. There is no version input.
Retry only an unpublished version.

Release guards cover Hub, Setup, Updater, and Installation sources, Hub
packaging scripts, both publishing workflows, and the [shared ProjectSystem
inputs](package-version-graph.md). Those inputs include the public Skill
Pack and repository-level .NET build inputs. Advance the Hub version
when a release input changes.

Hub publishes a stable three-part version higher than every existing
stable `hub-v` tag. Both release workflows run the
[release version check](../../scripts/hub/Get-HubReleaseVersion.ps1),
including before packing NuGet dependencies for a Hub release. Local
preview builds stay outside that channel.

CI also checks for an existing `hub-v<major>.<minor>.<patch>` tag or
release, runs tests and version checks, builds the artifacts, and
publishes the matching GitHub Release. Existing tags and releases are
immutable. For rollback, reinstall a known-good artifact. A corrected
release needs a higher version.

Build self-contained NativeAOT artifacts on runners matching the target
operating system. Each release includes `lakona-hub-manifest.json` and
the following platform assets. The SDK ships separately.

| Platform | Assets | Installation and update |
| --- | --- | --- |
| Windows x64 | `Lakona.Hub.Setup.exe` and `lakona-hub-<version>-win-x64-user.zip` | Offline per-user setup and an independent updater. Existing MSI users must run the EXE once. |
| macOS x64 and arm64 | A DMG for each architecture | Hub opens the verified DMG for installation. |
| Linux x64 | DEB, RPM, and `.pkg.tar.zst` assets with `linux-x64` in their names | Supported glibc-based Debian, RPM, and Arch families use their distribution package managers. |

### Check and Install an Update

Hub checks when the main window opens and regains focus. A successful
result stays fresh for one hour, including an available update.
Returning to the window during an active check queues no extra work.
Select the installed version above **Help & feedback** to open the update
dialog. **Check for updates** requests a fresh check. If an update is
available, the dialog action and the **Update** button beside the
version use the same installer flow.

Both available and no-update results are scoped to the installed version
and platform identifier, including architecture and installation channel.
Legacy settings remain readable. A check without that identity or from a
different installation is discarded and refreshed. In particular, a cached
`win-x64` MSI cannot be reused after migration to `win-x64-user`.
Hub checks compatibility before downloading and again before installer
handoff. A change while the dialog is open requires a fresh check and a
new selection before installing.

Hub compares stable `hub-v<major>.<minor>.<patch>` tags across the release
listing, including later pages. It skips drafts and prereleases and reads only
the manifest of the highest version newer than the installed Hub. A missing
or inconsistent manifest or a missing package for the current platform fails
the check. Hub never silently falls back to an older release.

The window delegates checking and installation to the update module.
It owns GitHub discovery, release and platform selection, version
comparison, downloads, verification, staging, installer launch, and
recovery. Platform detection runs during a check. An unsupported Linux
environment reports an update error and still allows Hub to start.

1. Fetch release assets and manifests via HTTPS from the GitHub API and
   GitHub Releases. Validate the manifest's tag, version, and repository. Release
   permissions stay with the publishing job. The desktop client never
   receives a GitHub token.
2. Stream the selected full asset to staging. Report actual bytes
   against the manifest size, with a determinate percentage and transfer
   count. Show verification and installer launch as distinct stages.
3. Verify length and SHA-256 against the manifest before launching the
   installer. Reuse staged files only after rechecking them. A download
   or verification failure leaves the installed Hub unchanged.

### Linux Packages

Linux invokes the distribution package manager through PolicyKit, waits
for its result, and restarts Hub on success. The package manager retains
ownership under `/usr/lib/lakona-hub`. Surface its diagnostics on failure,
including a pacman database lock during another system update.
Platform-managed application files stay outside the Windows updater.

On Arch Linux and derivatives such as Omarchy, download the `.pkg.tar.zst`
asset and install it with `sudo pacman -U`, passing the downloaded file.
Hub detects the Arch package family and uses `pacman -U` for in-app updates.
Release CI installs the package with pacman in an Arch Linux container and
runs the installed executable's NativeAOT smoke test.

Inside Flatpak, Hub identifies the host through `/run/host/os-release`
and checks host package managers under `/run/host/usr/bin`. Installation
and restart use `flatpak-spawn --host`. The IDE must already allow host
commands and expose the tools. PolicyKit still handles authorization.
The downloaded package must be reachable at the same absolute host path,
as in Rider's per-app data directory under `~/.var/app`.
Missing tools and permission failures surface as update errors. Hub
leaves Flatpak permissions unchanged.

## Windows User-Scoped Installation

An offline NativeAOT setup bootstrap and an independent Avalonia updater
share the installation logic. The updater reuses Hub's color dictionary
without depending on Hub features. First installation, repair, and updates
use the same verified payload, staging, startup confirmation, and recovery
code. There is no background service or delta patching.

### Files and Registration

```txt
%LOCALAPPDATA%/Programs/Lakona Hub/
  Lakona.Hub.exe
  Lakona.Hub.Updater.exe
  ... NativeAOT payload and signed file manifest

%LOCALAPPDATA%/Lakona/Hub/
  user-settings.json and existing Hub-owned state
  updates/<version>/<platform>/
  installer/
    lock, journal.json, health.json, installation.log
    staging/, backup/, setup-<id>/, handoff-<id>/
```

Setup creates a current-user Start menu shortcut and uninstall entry,
leaving `PATH` and `Program Files` alone. A compact borderless window shows
the Hub identity, one Install action, and a close control. Progress and
diagnostics appear only after the operation starts. Run setup again for
updates or repair. Uninstall through Windows installed apps to remove
the application, shortcut, and registration. Projects, settings, and
downloaded SDKs stay in place. There is no implicit user-data removal.

### Existing MSI Users

New releases omit MSI packages. The old MSI updater cannot install the
new EXE.

Close the old Hub and run `Lakona.Hub.Setup.exe` once. Setup detects legacy MSI
registration by its existing UpgradeCode, installs and confirms the per-user
copy first, registers its shortcut, and then offers **Remove old installation**.
Settings already reside in per-user application data and need no copying.
Only Windows Installer removes the old machine-owned files, which may require
one final authorization prompt. Canceling or failing that removal leaves the
new Hub available and migration pending. Run setup again to retry. Migration
is complete only when MSI registration is gone. The new shortcut is registered
again after removal so legacy cleanup cannot leave it pointing at the old copy.

### Package Trust and Release Builds

Windows Authenticode publisher signing is deferred. Windows may warn
about unsigned executables. Setup must never suppress those warnings.
The update payload still requires an RSA-PSS/SHA-256 signature on its
file manifest. Bind every file to the signed manifest before activation.
Reject tampering, undeclared files, traversal, links, duplicate names,
wrong platforms, unsupported protocols, and downgrades.

The public update key is tracked in `src/Lakona.Hub.Installation/release-public.pem`.
Its private key lives in the repository Actions secret `HUB_UPDATE_PRIVATE_KEY`.
CI writes it to a temporary file, clears the environment variable before building,
and removes that file afterwards. No private key is embedded in a binary or
published artifact. The packager rejects a private key that does not match the
tracked public key. Do not replace this key without a tested trust-migration
plan. Installed clients pin it across releases.

On Windows, use a serviced .NET 10 SDK and the stable three-part Hub
version. Set `$manifestPrivateKeyPath` to the protected private key path
before running the packaging script from the repository root.

```powershell
$project = [xml](Get-Content -Raw -LiteralPath 'src/Lakona.Hub/Lakona.Hub.csproj')
$version = $project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
pwsh -NoProfile -File scripts/hub/New-HubUserSetup.ps1 `
  -Version $version -OutputRoot artifacts/hub-user-package `
  -ManifestPrivateKeyPath $manifestPrivateKeyPath
```

The optional `-SignScript` and `-PublisherThumbprint` must be supplied together
when Authenticode becomes available. The script receives `-FilePath`. The build
then checks certificate identity and Windows signature validity. The optional
`-RuntimeFrameworkVersion` selects the same serviced runtime and NativeAOT
compiler patch when the local SDK defaults to an older patch.

`New-HubRelease.ps1` requires the EXE and update ZIP under
`hub-win-x64-package`. The release manifest exposes only `win-x64-user`
for Windows. Setup's `--smoke-test` verifies and extracts the embedded
payload and opens and closes the updater without changing installation
or registration. A normal setup still requires the user to choose
Install or Repair.

### Handoff and Recovery

Hub retries downloads a bounded number of times and resumes only when the
server confirms the same asset. In addition to length and SHA-256 checks,
the pinned key authenticates the package.

1. Hub verifies the target package and launches its updater from an
   external handoff directory. It passes the parent process ID and start
   time, language, theme, and readiness marker. Hub waits up to 20 seconds
   for acceptance and exits only after a successful handoff.
2. The updater waits for that exact process to exit and acquires the
   per-user lock. A second installer fails promptly. The updater verifies
   staging, backs up the application, moves staging to the stable path,
   and starts Hub with a one-time token.
3. Journal transitions use atomic replacement and disk flushes. Startup
   succeeds only when the live process confirms the expected version and
   token after initialization. Record `confirmed` before registration
   and backup cleanup.

The backup is removed only after confirmation. If registration or cleanup
fails after confirmation, the transaction verifies the active version and
retries finalization once. A successful retry completes the install. A failed
retry preserves both errors and the journal, and setup reports pending
cleanup. A successful rollback before confirmation still reports the failed
install. Completion observers cannot change the outcome.

| Interruption | Recovery |
| --- | --- |
| Startup times out, exits early, or sends the wrong confirmation | Stop the failed child. Verify and restore the previous version when available, then relaunch it. A failed first install has no previous copy. |
| The journal already records `confirmed` | Verify the current installation, finish registration, and remove the backup. |
| The backup cannot be verified | Preserve both copies and offer diagnostics. An unrecognized backup without a journal also requires repair. |
| Setup or uninstall finds an interrupted operation | Recover from the journal first. Close Hub and retry the intended operation. Hub startup also checks for interrupted work. |

After stopping a failed child, wait up to five seconds for Windows to
release native files. Persistent locks remain errors. Scope process
checks and rollback cleanup to the installation's executable. An
unrelated running Hub must not block recovery or uninstall. Setup checks
the legacy MSI executable separately and migration checks it again
before invoking Windows Installer.

Canonicalize application, staging, and backup paths and check for links
before replacement or deletion. For uninstall or recovery, copy verified
helper files outside the application to avoid locks. Block window closing
during a transaction. Logs contain bounded stage names and exception
types and exclude project paths and credentials. Temporary cleanup
respects active file leases and retains only recent work. The application
has at most one staging directory and one rollback backup.

## Release Verification

### Windows Acceptance

Hub tests cover signed archive validation, lock contention, journal recovery,
startup-token validation, failed-start rollback, repair, downgrade rejection,
bounded download resume, and MSI-removal cancellation/failure/retry. Windows
release CI additionally runs the complete offline-setup smoke test and real
native installation, damaged-file repair, and preservation of user data on
uninstall before publication.

Ordinary process tests use isolated temporary installations. Developers
can leave their installed Hub running. Reserve real installation and MSI
acceptance for a clean, dedicated scope.

Set `LAKONA_HUB_ACCEPTANCE_PACKAGE` to the absolute path of the signed update
ZIP to enable `WindowsInstallerAcceptanceTests` on a clean Windows test host.
The test checks that the ZIP exists and refuses to replace an existing installation.
For local release acceptance also exercise an actual previous-version update
through `UpdaterLaunch` to verify the handoff between processes. Local
Windows acceptance leaves physical power loss, a clean VM, Authenticode
trust, and possible security prompts outside its scope.

### Release Budgets and Native Smoke Tests

Measure cold and warm startup, idle private working set, application
payload size, and the separate on-demand SDK download size. Verify
cancellation and cleanup of packaging child processes and successful
startup on a machine without a global .NET SDK.

Every release treats trim and AOT analysis warnings as errors. After each native
publish, CI starts the produced executable on the matching operating system and
runs the built-in `--aot-smoke-test`. That path initializes Avalonia and the main
window's compiled XAML, and exercises all three localization resources without
requiring a system SDK or network connection. It also switches a fully
initialized window through every supported language so compiled bindings and
settings persistence participate in the test. The native executable creates
a KCP console project with Docker Compose enabled, serializes the server
arguments into the Dockerfile and checks for the bundled Agent Skills.

SDK manager tests independently cover system discovery, official metadata
selection, streamed progress, integrity verification, version validation,
and atomic activation. Release packaging tests and the repository release
guards remain mandatory in addition to this executable smoke test. Do not
suppress unexplained trim or AOT warnings to make a release pass.
