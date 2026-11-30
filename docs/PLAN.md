# SupportPilot — project plan

**Goal:** a working, measured SupportPilot on GitHub by **18 Jan 2027**, ready to show in interviews. The job search target is an offer by 1 Feb 2027.

Every milestone ends with something that runs end to end and can be demoed. Features go through the factory (`/factory next`) in the order of [`factory/backlog.md`](../factory/backlog.md); I review and merge each branch.

## Timeline

```mermaid
gantt
    dateFormat YYYY-MM-DD
    axisFormat %d %b
    section Setup
    M0 Prerequisites + skeleton      :m0, 2026-12-01, 3d
    section Build
    M1 Walking skeleton               :m1, 2026-12-04, 11d
    M2 Agent with tools               :m2, 2026-12-15, 7d
    M3 Knowledge and quality          :m3, 2026-12-22, 14d
    M4 Production hardening           :m4, 2027-01-05, 7d
    section Ship
    M5 Launch                         :m5, 2027-01-12, 7d
```

## Milestones

### M0 — Prerequisites and skeleton (1–3 Dec)

- Install Python 3.12+ (on PATH) and Docker Desktop.
- Get an Anthropic API key from the Claude Console and add $10–20 of credit (see Decisions).
- First factory run: the solution skeleton.

**Done when:** `bash factory/checks.sh .` builds and tests the .NET solution and the Python package, and the factory has completed one job.

### M1 — Walking skeleton (4–14 Dec)

A ticket goes in, a model answer comes out, through the real architecture. No tools, no RAG yet.

- Gateway `POST /tickets` → RabbitMQ.
- AgentWorker consumes with retries and a dead-letter queue, calls the model, stores the answer.
- `GET /tickets/{id}` returns the status and answer.
- docker-compose runs everything locally.

**Done when:** `docker compose up`, post a ticket, get an answer. Tests cover the gateway, the consumer and failure paths with a fake model.

### M2 — Agent with tools (15–21 Dec)

- A **sample marketplace backend** inside the repo, with seeded data (users, orders, payments, disputes), so anyone can run the project without my private platform.
- McpServer exposes read tools over it: `get_order`, `get_payment`, `get_user_history`, scoped to the tenant.
- The agent loop calls tools, with step, tool-call and token limits.

**Done when:** "Why is my payment on hold?" is answered from the seeded order and payment data.

### M3 — Knowledge and quality (22 Dec – 4 Jan)

- RAG: ingest sample policies into pgvector; hybrid search returns chunks with citations.
- Agent answers policy questions with citations.
- Eval harness: 50+ golden cases across the five categories, deterministic checks first.
- GitHub Actions: build and tests on every PR; evals on demand (they cost tokens).

**Done when:** the eval run prints accuracy per category, and CI is green.

### M4 — Production hardening (5–11 Jan)

- Prompt-injection screening before the agent loop and before tool calls.
- `issue_refund` gated by human approval (an approve/reject endpoint is enough, no UI).
- OpenTelemetry traces and Langfuse: tokens, latency and cost per ticket.
- Fallback model when the primary fails.

**Done when:** the abuse cases in the eval set are blocked, a refund waits for approval, and each ticket's cost shows in Langfuse.

### M5 — Launch (12–18 Jan)

- Run the full eval set and fill the README **Results** table with real numbers.
- A 2-minute demo (GIF or video): a policy question, a dispute, an attack.
- ADRs for the five design decisions in `docs/decisions`.
- One real factory job copied to `docs/factory-examples` and linked from the README.
- LinkedIn post with the metrics.

**Done when:** a stranger can clone, run and understand the project from the README alone.

## Cut line

If time runs short, these go first, in this order: Azure deployment with Bicep, Kubernetes, an approval UI, the Python agent prototype. **Never cut:** tests, evals, guardrails and the Results table. They are what makes this project stand out.

## Risks

| Risk | Mitigation |
|---|---|
| A provider has an outage | Fallback to a second provider (M4); the provider is chosen in config behind one abstraction |
| LLM and factory token costs | Fakes in all unit tests; evals on demand, not on every push; small model for routine factory reviews |
| Holidays (22 Dec – 4 Jan) | M3 is deliberately two weeks; evals and RAG are the most learnable part |
| Scope creep | One backlog item = one factory job; anything new goes to the bottom of the backlog |
| The factory itself needs fixes | Fix it on `main` between jobs; never mid-job |

## Decisions

- **LLM provider (decided 30 Nov 2026):**
  - Primary: Claude through the Anthropic API — Claude Sonnet 5.5 for the agent loop, Claude Haiku 5.5 for cheap steps (injection screening, classification).
  - Fallback: Azure OpenAI, so the M4 fallback works across providers.
  - The provider is chosen in config behind one abstraction (`Microsoft.Extensions.AI`, with a thin adapter if the Anthropic C# SDK has no ready integration). Claude on Microsoft Foundry is the option if everything must run in Azure.
  - The app pays per token through the API; the Claude Pro subscription covers only Claude Code (the factory), not the app.
  - Rough cost: about $0.05 per ticket on Sonnet 5.5, $3–5 per full eval run, $15–30 for the whole project. Real numbers come from Langfuse in M4.
- **Marketplace data:** the sample backend in the repo; connecting the real freelance platform can come later through the same MCP tools.
