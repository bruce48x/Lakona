# Standards Comparison

Check the applicable rules at their source. Use the
[contributor workflow](../../../../CONTRIBUTING.md#standard-workflow),
[package boundaries](../../../../docs/contributing/engineering.md#package-boundaries),
[contributor guardrails](../../../../docs/contributing/engineering.md#contributor-guardrails),
and [testing requirements](../../../../docs/contributing/testing.md).
Identify the offending change and cite the exact section. Report missing
evidence when a workflow step cannot be verified from the tree.

## Select the comparison

For an explicit range, compare its endpoints and exclude worktree changes unless
requested. Otherwise use the supplied baseline or the reviewed commit from the
last complete report with a complete standards comparison for the same scope.

Resolve revisions with `git rev-parse --verify '<ref>^{commit}'`. Verify ancestry
with `git merge-base --is-ancestor <baseline> <target>`. Report an invalid
explicit comparison as blocked. Without a usable prior baseline, inspect the
in-scope tracked and non-ignored untracked files as an initial comparison.
Release dates and package versions cannot establish review coverage.

## Check the working tree

For a current-tree comparison with a baseline, inspect these changes separately.
Apply the requested paths throughout.

```bash
git diff <baseline> HEAD
git diff --cached HEAD
git diff
git ls-files --others --exclude-standard
```

Also check the staged and unstaged changes separately during an initial
comparison. A worktree edit can reverse a staged change and hide it in a net
diff. Read untracked files as additions.

Record the baseline or its absence, target commit, scope, worktree coverage,
and any omissions. A future baseline can cover only the committed content
actually checked. Uncommitted changes stay separate.
