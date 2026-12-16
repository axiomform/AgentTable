---
name: git
description: Apply this repository's Git conventions when planning, staging, committing, or reviewing changes. Covers commit timing, scope, message format, and amendments.
---

# Git commits

## Timing and scope

- For implementation tasks, commit each complete, independently reviewable change locally after appropriate validation unless the user asks otherwise. Leave unfinished changes uncommitted.
- Keep analysis, discussion, and read-only reviews free of repository changes and commits.
- Inspect the working tree and index before staging. Stage only the files or hunks for the current goal. Preserve unrelated changes, including anything already staged.
- Review the staged diff and the proposed message together. Each commit must cover one logical goal.

## Commit message

Write the subject and all three sections in English.

```text
<type>(<scope>): <summary>

Changes:
- <What changed>

Rationale:
- <Why the change was needed>

Validation:
- <Checks performed and their results>
```

- Choose an accurate Conventional Commits type and a required lowercase scope naming the affected project or functional area.
- Use a concise, lowercase imperative summary without a final period.
- Describe the actual change and its motivation. Report only checks you performed. Identify any relevant checks you skipped and explain why.

## Amendments and remote operations

- Prefer amending the latest commit only for a small correction to the same goal when the current task created that commit, it remains unpushed, and no new logical change has begun.
- Push only when explicitly requested. Obtain explicit authorization before discarding work or rewriting history beyond the amendment described above.
