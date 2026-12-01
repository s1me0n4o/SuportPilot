"""Opt-in test against the compose PostgreSQL (pgvector). Run with SUPPORTPILOT_INTEGRATION_TESTS=1 and psycopg installed.

The DSN is RAG_DATABASE_URL if set, otherwise the compose default on POSTGRES_PORT (default 5432).
The test applies migration 0003 in its own temporary schema and drops it afterwards.
"""

import importlib.util
import os
import uuid
from datetime import datetime, timezone

import pytest

from rag.chunking import Chunk
from rag.store import PostgresChunkStore, StoredChunk
from support import REPO_ROOT

pytestmark = pytest.mark.skipif(
    os.environ.get("SUPPORTPILOT_INTEGRATION_TESTS") != "1" or importlib.util.find_spec("psycopg") is None,
    reason="integration tests run only with SUPPORTPILOT_INTEGRATION_TESTS=1, psycopg and infra/docker-compose.yml up",
)

MIGRATION = REPO_ROOT / "src" / "Database" / "Migrations" / "0003_create_policy_chunks.sql"
NOW = datetime(2026, 12, 1, 12, 0, tzinfo=timezone.utc)


def dsn() -> str:
    configured = os.environ.get("RAG_DATABASE_URL", "").strip()
    if configured:
        return configured
    port = os.environ.get("POSTGRES_PORT", "").strip() or "5432"
    return f"postgresql://supportpilot:supportpilot@localhost:{port}/supportpilot"


def stored(tenant: str, document: str, index: int, value: float) -> StoredChunk:
    chunk = Chunk(tenant, document, index, "Title", "Section", f"{tenant}/{document}.md", f"{tenant} text {index}")
    return StoredChunk(chunk=chunk, embedding=[value] * 1024, embedding_model="fake", ingested_at=NOW)


@pytest.fixture
def schema():
    import psycopg

    name = f"rag_test_{uuid.uuid4().hex}"
    with psycopg.connect(dsn(), autocommit=True) as admin:
        admin.execute(f"CREATE SCHEMA {name}")
    try:
        with psycopg.connect(dsn(), options=f"-c search_path={name},public") as connection:
            connection.execute(MIGRATION.read_text(encoding="utf-8"))
            connection.commit()
        yield name
    finally:
        with psycopg.connect(dsn(), autocommit=True) as admin:
            admin.execute(f"DROP SCHEMA IF EXISTS {name} CASCADE")


def test_replace_tenant_replaces_only_that_tenant(schema: str):
    import psycopg

    def connect():
        return psycopg.connect(dsn(), options=f"-c search_path={schema},public")

    store = PostgresChunkStore(connect)
    store.replace_tenant("acme", [stored("acme", "fees", 0, 0.1), stored("acme", "fees", 1, 0.2)])
    store.replace_tenant("globex", [stored("globex", "fees", 0, 0.3)])

    store.replace_tenant("acme", [stored("acme", "payments", 0, 0.4)])

    with connect() as connection:
        rows = connection.execute(
            "SELECT tenant_id, document_id, chunk_index, embedding_model, ingested_at, vector_dims(embedding) "
            "FROM policy_chunks ORDER BY tenant_id, document_id, chunk_index"
        ).fetchall()
    assert rows == [
        ("acme", "payments", 0, "fake", NOW, 1024),
        ("globex", "fees", 0, "fake", NOW, 1024),
    ]


def test_failed_replace_keeps_previous_rows(schema: str):
    import psycopg

    def connect():
        return psycopg.connect(dsn(), options=f"-c search_path={schema},public")

    store = PostgresChunkStore(connect)
    store.replace_tenant("acme", [stored("acme", "fees", 0, 0.1)])

    with pytest.raises(psycopg.Error):
        # Duplicate primary key on the second insert: the whole replace rolls back.
        store.replace_tenant("acme", [stored("acme", "payments", 0, 0.2), stored("acme", "payments", 0, 0.3)])

    with connect() as connection:
        rows = connection.execute("SELECT document_id FROM policy_chunks WHERE tenant_id = 'acme'").fetchall()
    assert rows == [("fees",)]
