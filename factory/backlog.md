# Backlog

`/factory next` takes the first unchecked item. Keep each item one job: small
enough for one builder, with a clear outcome. The milestones are in
[docs/PLAN.md](../docs/PLAN.md).

## M0 — Skeleton

- [x] Solution skeleton: .NET solution with Gateway, AgentWorker, McpServer and Shared projects, an xUnit test project for each, and a Python rag package with a pytest test, so factory/checks.sh builds and tests everything → 001-solution-skeleton

## M1 — Walking skeleton

- [x] docker-compose with RabbitMQ and PostgreSQL, plus a health check endpoint on the Gateway → 003-compose-health-check
- [ ] Gateway: POST /tickets accepts a ticket for a tenant, validates it, stores it as Pending in PostgreSQL and publishes it to RabbitMQ
- [ ] AgentWorker: consume tickets from RabbitMQ with retries and a dead-letter queue
- [ ] AgentWorker: answer a ticket with one model call through Microsoft.Extensions.AI (provider from config) and store the answer; GET /tickets/{id} returns status and answer

## M2 — Agent with tools

- [ ] Sample marketplace backend: seeded users, orders, payments and disputes per tenant, with a small read API
- [ ] McpServer: read tools get_order, get_payment, get_user_history over the sample backend, scoped to the tenant
- [ ] AgentWorker: agent loop with MCP tool calling and step, tool-call and token limits

## M3 — Knowledge and quality

- [ ] RAG: sample policy documents and ingestion into pgvector with chunking and embeddings
- [ ] RAG: hybrid search (BM25 + vector) endpoint that returns chunks with citations
- [ ] AgentWorker: retrieve policies through the RAG service and answer with citations
- [ ] Evals: harness with 50+ golden cases by category and deterministic checks, runnable with pytest
- [ ] CI: GitHub Actions running factory/checks.sh on every PR, and evals on manual trigger

## M4 — Production hardening

- [ ] Guardrails: prompt-injection screening before the agent loop and before tool calls
- [ ] McpServer: issue_refund tool gated by human approval, with approve and reject endpoints
- [ ] Observability: OpenTelemetry traces and cost per ticket in Langfuse
- [ ] AgentWorker: fall back to the secondary provider (Azure OpenAI) when the primary (Claude) fails
