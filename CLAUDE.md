# SupportPilot — working rules

## Git

- **Never push.** Every push goes through the owner, who reviews the changes first.
- Never force-push, rewrite history or delete branches.
- On `main`, commit only when asked, with a short message that says what changed and why.
- Factory jobs commit on their own `factory/<job-id>` branch, never on `main`, and never merge.
  The owner reviews each factory branch and merges it.

## Tests

- **Every feature ships with tests**, in the same change as the code. A feature without tests is not done.
- Cover the main path, edge cases and failure cases (invalid input, timeouts, a tool or LLM call that fails).
- Every bug fix gets a test that fails without the fix.
- Run the tests before calling a task done, and report the result honestly, failures included.
- .NET: xUnit, in a `*.Tests` project next to the project it tests (for example `src/Gateway` → `tests/Gateway.Tests`).
- Python: pytest, in a `tests/` folder inside each package (`python/rag/tests`, `python/evals/tests`).
- Web: Vitest + Testing Library in `web/tests` (mirroring `web/src`), with a fake `fetch`: never a real Gateway.
- Unit tests never call a real LLM or external service: use fakes or mocks. Real calls belong only in the eval harness.

## Validation

- Run all checks: `bash factory/checks.sh .` — builds and tests the .NET solution and every `python/*` package with a `tests/` folder.
- Web: `cd web && npm ci --ignore-scripts && npm run check` (lint, strict typecheck, tests, build; Node 22.12+). `checks.sh` runs it once its web step is on `main`.
- Setup: the .NET 9 SDK (NuGet restore happens in `dotnet build`) and Python 3.12+ with `pytest` installed (`python -m pip install pytest`). Then run `bash factory/checks.sh .`.

## Factory

New features go through the factory: `/factory <feature>` or `/factory next` (from `factory/backlog.md`).
Spec → build → gate (`factory/gate.sh`) → reviews → decision. The orchestrator is
`.claude/skills/factory/SKILL.md`; the agents are in `.claude/agents/`. Jobs run in
`../SuportPilot-factory/<job-id>` worktrees and end on a branch for the owner to merge.
