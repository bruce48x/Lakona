# Architecture And Complexity Review

Run `$lakona-architecture-review` explicitly from the repository root. Use the
review to decide which changes would reduce real maintenance cost or failure
risk while preserving the capabilities people rely on.

## Scope

By default, review the current repository as a whole. Use the tracked inventory
and the architecture authorities in [CONTRIBUTING](../../CONTRIBUTING.md) to
identify maintained areas, including tooling, samples, tests, and delivery
scripts. Follow important behavior across those areas. Go deepest where a
change is hard to make safely or a failure could spread.

An explicit path, commit range, or scenario sets the scope. Read the relevant
authorities and inspect neighboring code as evidence without counting it as
reviewed. Git history can explain a design even when the review concerns its
current behavior.

## Evidence

A test can establish that a feature works while leaving its design cost
unexamined. Compare alternatives under the same requirements. Distinguish the
best design from scratch from the benefit of changing today's system, including
migration costs and [compatibility obligations](../../CONTRIBUTING.md).

For consumer experience, inspect actual generated projects and what a developer
must change to use or upgrade them. For runtime behavior, trace ownership across
startup, normal use, failure, and shutdown. Pay attention to resource limits,
recovery guarantees, and what operators can diagnose.

Separate observations in code from reproduced failures and measured effects.
Support performance claims with repeatable measurements under equivalent
workloads and disclose trade-offs. Follow the [performance](../performance.md)
and [benchmarking](../framework-benchmarking.md) guidance.

Repository-wide reviews, explicit change ranges, and requested standards audits
include a standards comparison. Honor the requested range or baseline.
Otherwise use the last complete standards review of the same scope, or check
the current tree within scope if none qualifies. The baseline limits only the
standards check. For a focused design question, apply the relevant rules
directly. Cite the rule file and section for any breach and distinguish it
from a design judgment.

## Report

Reviews are read-only. Preserve existing changes and compare
`git status --porcelain=v1 --untracked-files=all` before and after. Save the
report under the repository root at
`.tmp/lakona-architecture-review-<yyyyMMdd-HHmmss>.md` and use the matching
directory under `.tmp/` for scratch work. Only an explicit request permits a
tracked report under `docs/plans/`. Implementation requires a separate request.

Group related symptoms by cause and number the findings for discussion. Cite
specific files or symbols, explain the consequence, and describe the smallest
useful way to verify an uncertain claim. Include counterevidence that could
change the recommendation. A review can have zero findings.

Record the reviewed commit, scope, worktree changes, coverage, and gaps.
Distinguish paths traced in depth from areas sampled or excluded. Mark the
report `Complete` only when the requested scope is covered. Otherwise use
`Incomplete` or `Blocked` and say where to resume. Only a complete standards
comparison in a complete report can establish a baseline for the scope checked.
Return the report's absolute path and a concise summary.
