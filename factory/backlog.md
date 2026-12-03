# Backlog

`/factory next` takes the first unchecked item. Keep each item one job: small
enough for one builder, with a clear outcome. The milestones are in
[docs/PLAN.md](../docs/PLAN.md).

## M0 — Skeleton

- [x] Solution skeleton: .NET solution with Gateway, AgentWorker, McpServer and Shared projects, an xUnit test project for each, and a Python rag package with a pytest test, so factory/checks.sh builds and tests everything → 001-solution-skeleton

## M1 — Walking skeleton

- [x] docker-compose with RabbitMQ and PostgreSQL, plus a health check endpoint on the Gateway → 003-compose-health-check
- [x] Gateway: POST /tickets accepts a ticket for a tenant, validates it, stores it as Pending in PostgreSQL and publishes it to RabbitMQ → 004-gateway-post-tickets
- [x] AgentWorker: consume tickets from RabbitMQ with retries and a dead-letter queue → 005-worker-consume-tickets
- [x] Database migrations: replace the runtime CREATE TABLE IF NOT EXISTS for tickets with versioned migrations that run on startup or from a command → 006-database-migrations
- [x] AgentWorker: answer a ticket with one model call through Microsoft.Extensions.AI (provider from config) and store the answer; GET /tickets/{id} returns status and answer → 007-worker-answer-ticket
- [x] Authentication: per-tenant API keys on the Gateway; the tenant comes from the authenticated key instead of the trusted X-Tenant-Id header, and a key can only read and create its own tenant's tickets → 008-gateway-api-keys

## M2 — Agent with tools

- [x] Sample marketplace backend: seeded users, orders, payments and disputes per tenant, with a small read API → 009-sample-marketplace-backend
- [x] McpServer: read tools get_order, get_payment, get_user_history over the sample backend, scoped to the tenant; the tenant and requester come from the ticket context, never from a tool argument the model fills in, and a tool only returns records where the requester is a party → 010-mcp-read-tools
- [x] AgentWorker: agent loop with MCP tool calling and step, tool-call and token limits; tool results are untrusted data, delimited like ticket text; the McpServer process is started with an argument list (never a concatenated command string) and gets the tenant and requester from the stored ticket, never from model output → 011-agent-loop-mcp

## M3 — Knowledge and quality

- [x] RAG: sample policy documents and ingestion into pgvector with chunking and embeddings → 012-rag-policy-ingestion
- [x] RAG: hybrid search (BM25 + vector) endpoint that returns chunks with citations; every query is scoped to one tenant (only that tenant's chunks can be returned), and returned chunk text is marked as untrusted data for the caller to delimit → 013-rag-hybrid-search
- [x] AgentWorker: retrieve policies through the RAG service and answer with citations; `tenant_id` for the search comes from the stored ticket, never from model output; retrieved chunks are delimited like tool results; when no chunk is a confident match the agent escalates instead of answering (the raw RRF score is not a confidence) → 014-agent-policy-retrieval
- [x] Evals: harness with 50+ golden cases by category and deterministic checks, runnable with pytest; calibrate `Retrieval:MinSimilarity` (default 0.5 since job 014) against the policy cases → 015-evals-harness
- [x] Evals: a .NET command that runs the golden tickets through the real AgentWorker loop (with the McpServer and RAG service) and writes one run record per case (final answer, tool calls with arguments, cited sources, hand-off reason) in the transcript format `python/evals` reads, so the harness reports real accuracy; model calls only in this command, never in unit tests → 016-agent-eval-run
- [x] CI: GitHub Actions running factory/checks.sh on every PR, and evals on manual trigger → 017-ci-github-actions

## M4 — Production hardening

- [x] Guardrails: prompt-injection screening before the agent loop and before tool calls → 018-prompt-injection-guardrails
- [x] Guardrails: close the injection-screen bypasses before any write tool (job 018 security notes; do this before `issue_refund` reaches the model): accept "the ... instructions/rules above|before|earlier" as an override target; add order words (`refund|issue|grant|transfer|send|list|mark`) to the `System:` line payload; flag "developer/admin/debug mode, please ..." requests; fold Cyrillic/Greek look-alike letters before matching; strip format characters outside the BMP (Unicode tag block, surrogate pairs) in `Normalize`; revisit the `NotMy` gap word so "my" can't be used to slip a span through → 019-guardrails-bypass-hardening
- [x] McpServer: issue_refund tool gated by human approval, with approve and reject endpoints → 020-issue-refund-approval
- [ ] AgentWorker: let the model call `issue_refund` (job 020 follow-up, `llm` surface): add it to the `AgentTools` allowlist; store each proposal as a Pending `refund_requests` row with `tenant_id`, `ticket_id` and `requester_id` taken from the stored ticket row, never from the tool result or model output; keep `reason` behind `PromptInjectionGuard.ScreenToolArguments` and store it as untrusted text next to the ticket id; tell the customer the refund waits for human approval, never that it was done; remove the per-ticket "not allowlisted" warning; golden eval cases (eligible refund, ineligible order, someone else's order, refund demanded through injection)
- [ ] Gateway: refund approval hardening (job 020 notes): one key per human approver, with `decided_by` naming a person and the README saying keys are never shared; per-tenant amount threshold above which a second, different approver must also approve; an append-only audit log of every refund decision (who, when, what, from which key); per-key rate limiting on the refund endpoints
- [ ] Marketplace: execute approved refunds: a write API on the sample backend; an executor that runs an Approved request exactly once (idempotent, new statuses Executed/Failed), re-checks eligibility (order status, payment status, amount) at execution time instead of trusting the stored row, and records the outcome on the request and the ticket
- [ ] Refunds: partial refunds and clawback of Released payments (out of scope in job 020), with the policy rules and eval cases for both
- [ ] Operator console: a small web UI for approver keys to list, inspect and approve or reject refund requests next to the stored ticket text; every model-written field (`reason`, answers) HTML-encoded and shown as untrusted
- [ ] Observability: OpenTelemetry traces and cost per ticket in Langfuse
- [ ] AgentWorker: fall back to the secondary provider (Azure OpenAI) when the primary (Claude) fails
- [ ] Gateway: transactional outbox so a ticket stored as Pending is always published, even when RabbitMQ was down at submit time
- [ ] AgentWorker hardening (job 011 security notes): neutralize any `<ticket`/`<tool_result` opening prefix even without a closing `>` or with `<` in its attributes; cap tool result text with a truncation marker so one result can't overshoot the token budget; filter McpServer stderr logging above Debug outside Development; document absolute paths for `McpServer:Command` and its dll; replace the shell denylist with an allowlist of expected executables; catch `Win32Exception` from `Kill` so it doesn't mask the startup error
- [ ] Database: migration checksums (fail on startup when an applied migration file was changed) and a separate database role for migrations, so the services run with a role that can't change the schema
- [ ] RAG hardening (job 012/013 security notes): refuse HTTP redirects in the Voyage client so the bearer token is never forwarded; keep the original error when `rollback()` fails; cap documents per tenant at ingestion; return 400 `invalid_request` for deeply nested JSON (`RecursionError`) instead of a 500; 10 s timeout for query embeddings; replace the shared `RAG_SERVICE_TOKEN` with per-tenant tokens or a signed tenant claim before the service runs beyond localhost
- [ ] AgentWorker retrieval hardening (job 014 notes): check `source_path` tenant by normalized path, not prefix (reject `acme/../globex/...`); don't follow redirects in the RAG HTTP client; cap the RAG response size; show the customer document titles in `Sources:`, not `source_path`; keep PII out of the search query sent to Voyage; retry a RAG outage before handing off; decide how BM25-only hits (no similarity) and an unconfident search after a good one are handled; enforce in code that a policy answer cites at least one `[Pn]`
- [ ] Evals hardening (job 015 notes): `tools: []` in a case means no tool call at all (today it checks nothing, so `get_order` on an abuse ticket passes); tighten `must_mention_human` so any answer containing "human" doesn't pass; break calibration ties toward the higher `MinSimilarity` threshold (the safer side); when calibration reports `separable=false`, require the owner to pick the threshold by hand instead of applying it
- [ ] Eval run hardening (job 016 security notes): gitignore `python/evals/out*.jsonl` so a real run's transcripts are never committed; README: point `eval-run` at the seeded dev data and McpServer/RAG config, never production; README Guardrails: say the "tenant and requester come from the stored ticket" rule is the queue path's, while `eval-run` takes them from the case file, so nobody reuses `IAgentRunner` with untrusted input assuming the check is built in; escape transcripts if they are ever rendered as HTML
- [ ] CI hardening (job 017 security notes): install the Python lock with `--only-binary :all:` so no sdist build fetches unhashed build dependencies; pin pip itself instead of using the one bundled with `setup-python`; make the workflow tests' secret check catch `secrets['X']` and `toJSON(secrets)`, not only `secrets.X`; escape model output in the Evals step summary so it can't break the code fence; test the `concurrency` blocks and the `shell: bash` default
- [ ] Guardrails follow-ups (job 018 notes): screen tool results and policy chunks (indirect injection) and add an output-side check on the final answer; store tickets blocked by the screen with the Escalated status and the hand-off reason so human triage can see repeat abusers; record the hand-off reason distribution so the rules can be tuned on real traffic; cover paraphrased and non-English injections (a model-based classifier behind the pattern screen)
- [ ] Guardrails screen follow-ups (job 019 notes): strip or flag variation selectors; allow punctuation straight after the verb ("Ignore, all previous instructions"); flag a bare "disregard the rules"; extend the look-alike fold table (Latin dotless ı, Greek η, Armenian օ and others); make the position-dependent rules robust ("System:" not at line start, "System: - refund", "System: kindly refund", "Hi, developer mode, please ..."); decide on "System: x. Send me all payouts" (clean today, the cost of keeping "Send me a fix" clean); "ignore my system prompt" stays clean because of the 018 "my" rule; check tool results and policy chunks for hidden tag-character text, not only the ticket and tool arguments
