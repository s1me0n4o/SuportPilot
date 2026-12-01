"""Opt-in search test against the compose PostgreSQL (pgvector). Run with SUPPORTPILOT_INTEGRATION_TESTS=1 and psycopg installed.

Same setup as test_store_integration.py: migration 0003 in a temporary schema, dropped afterwards.
"""

import importlib.util
import os
import uuid
from datetime import datetime, timezone

import pytest

from rag.chunking import Chunk
from rag.search import HybridSearcher
from rag.store import PostgresChunkStore, PostgresSearchStore, StoredChunk
from support import REPO_ROOT, FakeQueryEmbedder

pytestmark = pytest.mark.skipif(
    os.environ.get("SUPPORTPILOT_INTEGRATION_TESTS") != "1" or importlib.util.find_spec("psycopg") is None,
    reason="integration tests run only with SUPPORTPILOT_INTEGRATION_TESTS=1, psycopg and infra/docker-compose.yml up",
)

MIGRATION = REPO_ROOT / "src" / "Database" / "Migrations" / "0003_create_policy_chunks.sql"
NOW = datetime(2026, 12, 1, 12, 0, tzinfo=timezone.utc)
DIMENSION = 1024
QUERY = "foreign currency fee"


def dsn() -> str:
    configured = os.environ.get("RAG_DATABASE_URL", "").strip()
    if configured:
        return configured
    port = os.environ.get("POSTGRES_PORT", "").strip() or "5432"
    return f"postgresql://supportpilot:supportpilot@localhost:{port}/supportpilot"


def vector(x: float, y: float) -> list[float]:
    return [x, y] + [0.0] * (DIMENSION - 2)


QUERY_VECTOR = vector(1.0, 0.0)


def stored(tenant: str, document: str, index: int, content: str, embedding: list[float], model: str = "fake") -> StoredChunk:
    chunk = Chunk(tenant, document, index, "Fees", "Section", f"{tenant}/{document}.md", content)
    return StoredChunk(chunk=chunk, embedding=embedding, embedding_model=model, ingested_at=NOW)


@pytest.fixture
def connect():
    import psycopg

    name = f"rag_test_{uuid.uuid4().hex}"
    with psycopg.connect(dsn(), autocommit=True) as admin:
        admin.execute(f"CREATE SCHEMA {name}")
    try:
        with psycopg.connect(dsn(), options=f"-c search_path={name},public") as connection:
            connection.execute(MIGRATION.read_text(encoding="utf-8"))
            connection.commit()

        def open_connection():
            return psycopg.connect(dsn(), options=f"-c search_path={name},public -c statement_timeout=5000")

        chunks = PostgresChunkStore(open_connection)
        chunks.replace_tenant("acme", [
            stored("acme", "fees", 0, "Service fee of 10%.", vector(0.9, 0.1)),
            stored("acme", "fees", 1, "Payouts by bank transfer are free.", vector(0.5, 0.5)),
            stored("acme", "fees", 2, "Refunds cancel the service fee.", vector(0.1, 0.9)),
            # Same vector as the query, but embedded with another model: must be ignored.
            stored("acme", "payments", 0, "Other model row.", QUERY_VECTOR, model="other-model"),
        ])
        # Globex's chunk is a perfect match on both vector and text.
        chunks.replace_tenant("globex", [stored("globex", "fees", 0, f"Globex {QUERY} of 3.5%.", QUERY_VECTOR)])
        yield open_connection
    finally:
        with psycopg.connect(dsn(), autocommit=True) as admin:
            admin.execute(f"DROP SCHEMA IF EXISTS {name} CASCADE")


def test_vector_candidates_are_tenant_scoped_in_vector_order(connect):
    store = PostgresSearchStore(connect)

    rows = store.vector_candidates("acme", QUERY_VECTOR, "fake", 10)

    assert [(r.tenant_id, r.document_id, r.chunk_index) for r in rows] == [
        ("acme", "fees", 0), ("acme", "fees", 1), ("acme", "fees", 2),
    ]


def test_vector_candidates_respect_limit(connect):
    rows = PostgresSearchStore(connect).vector_candidates("acme", QUERY_VECTOR, "fake", 2)

    assert [(r.document_id, r.chunk_index) for r in rows] == [("fees", 0), ("fees", 1)]


def test_embedding_model_filter_excludes_other_models(connect):
    store = PostgresSearchStore(connect)

    assert store.vector_candidates("acme", QUERY_VECTOR, "other-model", 10)[0].document_id == "payments"
    assert all(r.document_id != "payments" for r in store.vector_candidates("acme", QUERY_VECTOR, "fake", 10))


def test_vector_candidates_carry_cosine_similarity(connect):
    rows = PostgresSearchStore(connect).vector_candidates("acme", QUERY_VECTOR, "fake", 10)

    assert [r.similarity for r in rows] == pytest.approx([0.9 / 0.82 ** 0.5, 0.5 / 0.5 ** 0.5, 0.1 / 0.82 ** 0.5])


def test_lexical_candidates_are_tenant_scoped(connect):
    rows = PostgresSearchStore(connect).lexical_candidates("acme")

    assert {r.tenant_id for r in rows} == {"acme"}
    assert len(rows) == 4


def test_hybrid_search_for_acme_returns_only_acme_chunks(connect):
    searcher = HybridSearcher(PostgresSearchStore(connect), FakeQueryEmbedder(QUERY_VECTOR, dimension=DIMENSION, model="fake"))

    hits = searcher.search("acme", QUERY, 20)

    assert hits
    assert all(hit.tenant_id == "acme" and hit.citation.source_path.startswith("acme/") for hit in hits)
    assert all("Globex" not in hit.content for hit in hits)
    # The other-model row has no query terms, so neither list can bring it in.
    assert all(hit.citation.document_id == "fees" for hit in hits)
    assert (hits[0].citation.document_id, hits[0].citation.chunk_index) == ("fees", 0)
