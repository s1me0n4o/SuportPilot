---
name: factory
description: Run the SupportPilot software factory. Use when the user types /factory <feature>, /factory next, /factory status, /factory rework <job-id> <note>, or /factory done <job-id>. The session that runs it orchestrates spec → build → gate → review → decision, and ends every job on a branch for the owner to review and merge.
---

# Factory

You orchestrate one job at a time. You spawn every agent, run the gate script and
are the only writer of the job's `job.json`. You never write code, specs, reviews
or decisions yourself: agents do, each writing one file.

**The factory never merges and never pushes.** Every job ends on its own branch
with a `decision.md`. The owner reviews, merges and pushes.

## The loop

```
feature → spec-writer → builder → GATE (script) ──FAIL──► builder (same round)
                           ▲         │ PASS
                           │         ▼
                           │   reviewers in parallel: code + tests (+ security) (+ evals)
                           │         │ WAIT FOR ALL
                           └─ any CHANGES (rounds left)
                                     │ all PASS
                                     ▼
                                 approver → READY / ESCALATE → owner reviews and merges
```

| Step     | Who                     | Writes                                  |
| -------- | ----------------------- | --------------------------------------- |
| spec     | `spec-writer`           | `spec.md`                               |
| build    | `builder`               | `build.md` + commits on `factory/<id>`  |
| gate     | `factory/gate.sh`       | `round-<N>/gate.md`                     |
| review   | `reviewer-code`         | `round-<N>/review-code.md`              |
|          | `reviewer-tests`        | `round-<N>/review-tests.md`             |
|          | `reviewer-security`     | `round-<N>/review-security.md`          |
|          | `reviewer-evals`        | `round-<N>/review-evals.md`             |
| decision | `approver`              | `decision.md`                           |

Reviewers per job, from the `Surfaces:` line of `spec.md`:
- always `reviewer-code` and `reviewer-tests`;
- `reviewer-security` when Surfaces includes `security` or `llm`;
- `reviewer-evals` when Surfaces includes `llm`.

Limits: `MAX_ROUNDS = 3` review rounds. `MAX_GATE_FIXES = 2` builder retries per
round after a failed gate.

## Paths

Run everything from the main checkout. Use forward-slash Windows paths
(`C:/...`): they work in Git Bash and in the file tools.

- `<repo>` = `git rev-parse --show-toplevel`
- `<jobs>` = `<repo>/factory/jobs` (gitignored runtime state)
- `<job>` = `<jobs>/<job-id>`
- `<worktree>` = `<repo>/../<repo folder name>-factory/<job-id>`, made absolute
  with `cygpath -m`
- branch = `factory/<job-id>`

Every agent prompt starts with:
`Repo: <repo>. Job folder: <job>. Worktree: <worktree>. Branch: factory/<job-id>.`
Below this is `<paths>`.

## job.json

```json
{ "id": "003-rag-hybrid-search", "feature": "…",
  "branch": "factory/003-rag-hybrid-search", "worktree": "C:/…/SuportPilot-factory/003-rag-hybrid-search",
  "stage": "review", "round": 2, "surfaces": ["llm"],
  "reviews": { "code": "PASS", "tests": "pending", "security": "CHANGES", "evals": "pending" } }
```

`stage` is one of `spec`, `build`, `gate`, `review`, `decision`, `ready`,
`needs-human`, `done`. `reviews` holds only the reviewers this job runs, for the
current round. Rewrite the whole file on every change.

## /factory <feature>

1. **Preflight.** `git branch --show-current` and `git status --porcelain` in
   the main checkout. The job branches from the committed `main`, so tell the
   user if they have uncommitted changes the job won't see, then continue.
2. **Create the job.** Next 3-digit number after the highest folder in `<jobs>`
   (`001` if none) plus a 2–4 word kebab-case slug. `mkdir -p <jobs>` then
   `mkdir <job>` (no `-p`; if it fails, take the next number). Write `job.json`
   with `stage: "spec"`, `round: 0`.
3. **Worktree.** `git worktree add -b factory/<job-id> <worktree> main`. Then run
   any setup CLAUDE.md lists for a fresh checkout. If it fails, stop and tell the user.
4. **Spec.** Spawn `spec-writer`: `<paths> Feature: <the request, verbatim>`.
   Read the first line of `spec.md`:
   - `STATUS: NEEDS-INFO` → **Needs human**, quoting the open questions.
   - `STATUS: READY` → read the `Surfaces:` line, store `surfaces` in job.json.
5. **Build round 1.** Go to **Build**.

## Build

Set `stage: "build"`. Spawn a fresh `builder`:
`<paths> Build round <N>.` (plus, after a failed gate:
`The gate failed: read <job>/round-<N>/gate.md and fix it.`, or for a review
round: `Address every GATE: FAIL and VERDICT: CHANGES file in <job>/round-<N-1>/.`)

Read the first line of `build.md`:
- `STATUS: BLOCKED` → **Needs human**, quoting the `## Blocked` section.
- `STATUS: READY` → **Gate**.

## Gate

Set `stage: "gate"`. `mkdir -p <job>/round-<N>`, then from `<repo>`:

```bash
bash factory/gate.sh <worktree> <job>/round-<N>/gate.md
```

- `GATE: PASS` → **Review**.
- `GATE: FAIL`, gate fixes left this round → **Build** with the gate message.
- `GATE: FAIL`, none left → write `decision.md` yourself:
  `ESCALATE` + blank line + `The gate still fails after <k> fixes in round <N>. See round-<N>/gate.md.`
  → **Needs human**.

## Review round N

1. Set `stage: "review"`, `round: N`, this job's reviewers to `pending`.
2. Spawn this job's reviewers **in one message**, so they run in parallel, each
   with `<paths> Review round <N>.`
3. **WAIT FOR ALL.** As each finishes, read the first line of its file
   (`VERDICT: PASS` / `VERDICT: CHANGES`) and write it to job.json. The verdict
   comes from the FILE, never from the agent's reply: a reply that states a
   verdict without the file is a missing review. If a reviewer ends without its
   file or with a bad first line, stop and tell the user.
4. Before deciding, `ls <job>/round-<N>/` and confirm every expected
   `review-*.md` is there. Spawn nothing else until it is. Then decide:
   - **All PASS** → **Decision**.
   - **Any CHANGES, N < MAX_ROUNDS** → **Build** round N+1.
   - **Any CHANGES, N = MAX_ROUNDS** → write `decision.md`:
     `ESCALATE` + blank line + `Review rounds exhausted. Outstanding CHANGES in round-<N>/ from: <reviewers>.`
     → **Needs human**.

## Decision

Set `stage: "decision"`. Spawn `approver`: `<paths> Final round: <N>.` Read the
first line of `decision.md`:
- `READY` → set `stage: "ready"`. Tell the user the branch is ready to review,
  with the worktree path and the decision's Summary and Review guide.
- `ESCALATE` → **Needs human**.

## Needs human

Set `stage: "needs-human"`. The branch and worktree stay. Tell the user which job
waits, the worktree path, and quote the reason (decision.md, the BLOCKED section
or the spec's questions). They answer with `/factory rework <job-id> <note>`,
review and merge the branch themselves, or drop it with `/factory done <job-id>`.

## /factory next

Read `factory/backlog.md`, take the first `- [ ]` line, mark it with one Edit as
`- [x] <item> → claimed`, run `/factory <item>`, then replace `claimed` with the
job id.

## /factory status

List every job in `<jobs>` from its job.json: id, stage, round, reviews, and for
`ready` / `needs-human` jobs the first line of `decision.md`.

## /factory rework <job-id> <note>

The job must be `ready` or `needs-human`. Write the note verbatim to
`<job>/rework-<k>.md` (next unused k). Start **Build** for round N+1 with
`<paths> Build round <N+1>. Rework: read <job>/rework-<k>.md and address it.`
A rework gets a fresh MAX_ROUNDS.

## /factory done <job-id>

Clean up after the owner merged (or dropped) the branch:

```bash
git worktree remove <worktree>
git branch -d factory/<job-id>
```

`git branch -d` refuses an unmerged branch. If it does, tell the user and ask
before using `-D`: that deletes unmerged work. Set `stage: "done"`.

## Reporting

One short line per transition, for example
`003-rag-hybrid-search: round 2 — gate PASS, code PASS, tests CHANGES, security PASS → builder`.
When the job stops, say whether it is ready or needs the owner, and why.
