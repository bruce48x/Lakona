---
name: lakona-architecture-review
description: Perform a read-only review of Lakona's architecture and framework health when explicitly requested.
metadata:
  internal: true
---

# Lakona Architecture Review

**If you built Lakona today, what would you keep, remove, redesign, or add to
deliver the same capabilities with less complexity?** Consider the people who
build, upgrade, and operate a game as well as the framework maintainers.

Follow [CONTRIBUTING](../../../CONTRIBUTING.md) and the
[review rules](../../../docs/contributing/architecture-review.md) for scope,
evidence, and reporting. Keep the review read-only. Use the
[Git comparison procedure](references/standards-pass.md) when checking
standards across revisions.

## Follow a real change

Pick a change a game developer actually makes. Trace it from what they write
through the code that runs. Who makes each decision? If a rule changes, which
other parts must independently reach the same answer? Where would a disagreement
first become visible?

Look in Git history for fixes that repeatedly touch the same boundaries. Read
the diffs to see whether they share a cause. Does a later check verify something
only that layer can know, or does it reconstruct an earlier decision?

Follow a failure along the same path. What else stops working, who can tell
why, and what happens on retry or recovery?

## Challenge the recommendation

Make the strongest case for keeping a mechanism from its history, callers,
and tests. What can change while the system is running? Trace that transition
without the mechanism. Would it now require a restart, a special case, or a
second implementation?

Compare a redesign with the smallest fix for the observed problem. Where
would the remaining cost fall?

Lead with the findings that matter most. Explain the cause, show the evidence,
and say what would change your conclusion. Keeping the design is a valid
outcome.
