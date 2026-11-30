# Backlog

`/factory next` takes the first unchecked item. Keep each item one job: small
enough for one builder, with a clear outcome.

- [ ] Solution skeleton: .NET solution with Gateway, AgentWorker, McpServer and Shared projects, an xUnit test project for each, and a Python rag package with a pytest test, so factory/checks.sh builds and tests everything
- [ ] Gateway: POST /tickets accepts a ticket for a tenant, validates it and publishes it to RabbitMQ
- [ ] AgentWorker: consume tickets from RabbitMQ with retries and a dead-letter queue
- [ ] AgentWorker: agent loop with tool calling via Microsoft.Extensions.AI, with step, tool-call and token limits
- [ ] McpServer: read tools get_order, get_payment, get_user_history over the marketplace backend, scoped to the tenant
- [ ] RAG: ingest policy documents into pgvector with chunking and embeddings
- [ ] RAG: hybrid search (BM25 + vector) endpoint that returns chunks with citations
- [ ] Evals: harness with golden cases by category and deterministic checks, runnable with pytest
- [ ] Guardrails: prompt-injection screening before the agent loop and before tool calls
- [ ] McpServer: issue_refund tool gated by human approval
- [ ] Observability: OpenTelemetry traces and cost per ticket in Langfuse
