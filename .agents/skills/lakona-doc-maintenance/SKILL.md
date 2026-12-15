---
name: lakona-doc-maintenance
description: Review or clean up Lakona contributor documentation when asked to assess accuracy, find missing design rationale, consolidate conflicting guidance, or retire obsolete material.
metadata:
  internal: true
---

# Lakona Doc Maintenance

**What would a contributor get wrong if they followed these docs today?
What would they have to rediscover if we deleted them?**

Follow [CONTRIBUTING](../../../CONTRIBUTING.md). An audit is read-only.
Apply requested fixes or cleanup within the authorized scope. Leave other
findings as proposals. Keep user-facing READMEs, samples, and blog content
out of edits unless requested, except for necessary link and label repairs.

## Read as a contributor

Start from the relevant entry point and follow a real task through the docs.
Where would a reader make a decision, and what would actually happen?
Check consequential claims against the implementation, configuration, tests,
or generated output. If they disagree, establish which behavior is intended
before recommending a change. Flag unresolved conflicts.

Imagine changing a default or a contract. Which pages would silently become
wrong? Look for independent copies even when they agree today. Keep the
definition with its owner and give other readers enough context and a link.
Keep explanations that serve a distinct purpose.

Before retiring a plan or merging pages, identify what only that text explains.
When a constraint seems arbitrary or a decision is missing, check the relevant
Git diffs and tests. What failure would the decision still prevent? Preserve
that rationale and active compatibility requirements in the current authority.
Retire completed plans and obsolete history once their useful content is safe.

## Check scope and evidence

For a full audit, compare the maintained contributor docs with the
[authority map](../../../CONTRIBUTING.md#required-reading) in both directions.
Use `git ls-files --cached --others --exclude-standard -- '*.md'` to find
material outside the map. Check for missing targets and competing or
unlisted authorities. A focused task only needs the affected paths.

Before a move, deletion, or heading change, search the repository for incoming
references, including filenames and fragments in scripts and hidden skills.
During cleanup, repair affected references and update the map when ownership
changes.

For a full audit or after edits, run
`pwsh -NoProfile -File scripts/rpc/check-docs-consistency.ps1` from the repo
root. After edits, recheck affected claims and run `git diff --check`.

Lead with the consequences for readers. Cite the claim and its evidence,
explain the proposed or applied fix, and state what remains unverified.
