# Lakona Project Agent Skills

A new Lakona project includes a copy of the official Skill Pack under
`.agents/skills/`. Commit it with the project. A teammate or CI agent
working from that checkout then has the same workflows and API examples
as the person who created it.

Each Tool or Hub release pairs a Skill snapshot with the Lakona package
versions it generates. For an existing project, start with the project's
copy, its package declarations, and its generated output. Installing
a newer Tool or Hub leaves that copy in place.

## Choose a Workflow

Generated `AGENTS.md` and `CLAUDE.md` differ only in their heading.
Read either one, then follow the relevant sections of the project README
and applicable scoped instructions. Reuse material already available in
the current context unless it changed. Load more when the scope expands
or required context is missing. This also applies to reading steps in
Skills and preserves the project's rules.

The following links point to the canonical workflows in the Lakona
repository. In a generated project, use the matching Skill directory
under `.agents/skills/`.

| Skill | Responsibility |
| --- | --- |
| [Define RPC contract](../../skills/lakona-define-rpc-contract/SKILL.md) | Shared contracts, stable wire IDs and serializer-compatible DTO evolution. |
| [Implement RPC service](../../skills/lakona-implement-service/SKILL.md) | Generated Hotfix binding, service-scoped call contexts and concurrent request coordination. |
| [Implement HTTP service](../../skills/lakona-implement-http-service/SKILL.md) | Hotfix-owned routes/handlers, listener exposure, raw-body security and durable acceptance. |
| [Implement component](../../skills/lakona-implement-component/SKILL.md) | Concurrent tools, resource registration, first Start/final Stop and optional stable State. |
| [Implement actor](../../skills/lakona-implement-actor/SKILL.md) | Stable Actor state, Hotfix Behavior, serialized turns, placement and actor lifecycle. |
| [Implement timer](../../skills/lakona-implement-timer/SKILL.md) | Actor-owned scheduled work and stable timer arguments. |
| [Implement Session lifecycle](../../skills/lakona-implement-session-lifecycle/SKILL.md) | Per-session disconnect, recovery and final cleanup policy. |
| [Integrate Game client](../../skills/lakona-integrate-game-client/SKILL.md) | Generated client ownership, connection progress, business login, recovery and disposal. |
| [Organize server](../../skills/lakona-organize-server/SKILL.md) | Assembly ownership, component identity/restart boundaries and project-owned directory choices. |

When an RPC or HTTP service needs a managed resource, follow the
component Skill as part of the authorized work. The handoff requires
no renewed approval. [Hotfix Components](../hotfix/components.md)
defines injection, State, and registration. The
[resource examples](../../skills/lakona-implement-component/references/resource-patterns.md)
give complete project-local patterns. The [Agar example](../hotfix/components.md#agar-example)
shows how a runnable sample uses them.

For client work, derive compatibility from project dependencies and
generated output. [Sessions](../session.md#game-client-lifecycle)
defines client lifecycle and recovery.

## How the Pack Reaches a Project

1. Lakona maintains canonical Skills and their references in
   `skills/<skill-name>/` alongside the framework APIs. Review a workflow
   with the API changes it describes. Add a Skill when recurring project
   work demonstrates the need.
2. ProjectSystem embeds the complete public tree into `Lakona.Tool` and
   `Lakona.Hub` releases. Each Skill has its own trigger and workflow. The official
   pack ships as one snapshot without per-Skill semantic versions or
   dependency resolution.
3. `AgentSkillsRenderer` contributes every file under
   `.agents/skills/<skill-name>/` to the same [validated generation plan](generation-architecture.md#pipeline)
   as project source and documentation. The initial Git commit includes
   the pack when Git initialization succeeds. The generated README tells
   developers to commit it even when that step is skipped.
4. Writing the embedded files requires no Node.js, network access, or
   separate installation. Other creation steps, including Unity or
   Tuanjie dependency restore and Web SDK generation, may still need
   package access.

## Existing Projects

An older Tool or Hub continues to generate its matching package and Skill
snapshot. A Lakona 1.x project can keep its instructions after 2.x Skills
ship. A machine's installed tools cannot establish which APIs the project
uses.

`lakona-tool new` and Hub use the same ProjectSystem creation interface.
Commands on existing projects must preserve Agent configuration. Hub
import and inspection are read-only and must never infer compatibility
from an Agent directory. Neither adapter manages Skill installation,
synchronization, update checks, replacement, or deletion for an existing
project. The distribution contract also excludes provenance tracking and
conflict handling.

## Authoring and Validation

Keep each public Skill usable in a generated project without a Lakona
source checkout. Reference only public APIs from its compatibility line.
Local links must resolve inside the bundled pack. Use adaptable example
names and avoid hard-coded sample namespaces. Keep sample-specific
mappings, framework implementation history, contributor scripts, and
internal test procedures in framework or sample documentation.

Authoring guidance must respect the [Hotfix role boundary](../hotfix/architecture.md#boundaries)
and [component contract](../hotfix/components.md), including the difference
between business exceptions and DI-owned components. Maintain runtime
contracts in those guides and self-contained workflows in the Skills.

Choose validation for the affected contracts. Reuse coverage and add tests
where meaningful gaps remain. Static checks can cover low-impact edits
that leave behavior unchanged. One build or test command can cover
several projects if it exercises the required dependency graph and
configuration. Once the checks and stage gates pass, repeat them only
for new changes, failures, or a concrete unresolved risk. Preserve
runtime evidence when the contract requires it and report what remains
unverified.

### Repository and Release Checks

| Change | Evidence to keep |
| --- | --- |
| Public Skill or reference | Repository Guards check metadata names, default-prompt targets, local references, and retired identifiers. Check document links as well. |
| Component examples | Generator and analyzer tests compile the complete C# resource examples from the reference document with real App and Hotfix roles. |
| Project generation or bundling | Compare every emitted file with the canonical pack. Verify the packed Tool and Hub artifacts in release smoke checks. |
| Lifecycle or hosting behavior | Exercise affected failure paths, including shared rollback deadlines, initial publication failure, partial root-factory cleanup, prepared-assembly unload, and shutdown ordering. |

Every listed Skill must support a representative workflow with the
applicable project checks, including Hotfix validation where relevant.
Select failure scenarios for the change being reviewed. A content edit
alone does not require every framework lifecycle test.

Changes under `skills/**` require **both Tool and Hub versions** to
advance because both ship the snapshot. See the
[package version graph](package-version-graph.md) and
[Hub release process](lakona-hub.md#release-and-update-contract).
