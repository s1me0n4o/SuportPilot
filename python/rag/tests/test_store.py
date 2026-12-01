import subprocess
import sys
import types
from datetime import datetime, timezone
from pathlib import Path

import pytest

from rag.chunking import Chunk
from rag.search import CandidateChunk
from rag.store import (
    DELETE_TENANT_SQL,
    INSERT_CHUNK_SQL,
    LEXICAL_CANDIDATES_SQL,
    VECTOR_CANDIDATES_SQL,
    PostgresChunkStore,
    PostgresSearchStore,
    StoredChunk,
    connect_postgres,
    vector_literal,
)
from support import RecordingConnection

PACKAGE_ROOT = Path(__file__).resolve().parents[1]
NOW = datetime(2026, 12, 1, 12, 0, tzinfo=timezone.utc)


class FakeCursor:
    def __init__(self, connection: "FakeConnection"):
        self.connection = connection
        self.closed = False

    def execute(self, sql, params=None):
        self.connection.executed.append((sql, params))
        if sql.startswith("INSERT"):
            self.connection.inserts += 1
            if self.connection.fail_on_insert == self.connection.inserts:
                raise RuntimeError("insert failed")

    def close(self):
        self.closed = True


class FakeConnection:
    """A DB-API connection that records statements and can fail on the N-th insert."""

    def __init__(self, fail_on_insert: int | None = None):
        self.fail_on_insert = fail_on_insert
        self.inserts = 0
        self.executed: list[tuple[str, tuple]] = []
        self.cursors: list[FakeCursor] = []
        self.commits = 0
        self.rollbacks = 0
        self.closed = False

    def cursor(self):
        cursor = FakeCursor(self)
        self.cursors.append(cursor)
        return cursor

    def commit(self):
        self.commits += 1

    def rollback(self):
        self.rollbacks += 1

    def close(self):
        self.closed = True


def stored(tenant: str, index: int, content: str = "Policy text; DROP TABLE x; 'quoted'") -> StoredChunk:
    chunk = Chunk(tenant, "fees", index, "Fees", "Service fee", f"{tenant}/fees.md", content)
    return StoredChunk(chunk=chunk, embedding=[0.5, -1.0, 2.0e-5], embedding_model="voyage-3.5", ingested_at=NOW)


def store_with(connection: FakeConnection) -> tuple[PostgresChunkStore, list[int]]:
    opened = []

    def connect():
        opened.append(1)
        return connection

    return PostgresChunkStore(connect), opened


def test_replace_deletes_tenant_then_inserts_in_one_transaction():
    connection = FakeConnection()
    store, opened = store_with(connection)
    chunks = [stored("acme", 0), stored("acme", 1, "Second chunk")]

    store.replace_tenant("acme", chunks)

    assert opened == [1]
    assert connection.executed[0] == (DELETE_TENANT_SQL, ("acme",))
    assert DELETE_TENANT_SQL == "DELETE FROM policy_chunks WHERE tenant_id = %s"
    assert [sql for sql, _ in connection.executed[1:]] == [INSERT_CHUNK_SQL, INSERT_CHUNK_SQL]
    assert connection.executed[1][1] == (
        "acme", "fees", 0, "Fees", "Service fee", "acme/fees.md", "Policy text; DROP TABLE x; 'quoted'",
        "[0.5,-1.0,2e-05]", "voyage-3.5", NOW,
    )
    assert connection.executed[2][1][2] == 1
    assert connection.executed[2][1][6] == "Second chunk"
    assert (connection.commits, connection.rollbacks, connection.closed) == (1, 0, True)
    assert all(cursor.closed for cursor in connection.cursors)


def test_sql_is_parameterized_and_casts_the_vector():
    connection = FakeConnection()
    store, _ = store_with(connection)

    store.replace_tenant("acme", [stored("acme", 0)])

    for sql, params in connection.executed:
        assert "Policy text" not in sql
        assert "acme" not in sql
        assert "%s" in sql
    assert "%s::public.vector" in INSERT_CHUNK_SQL


def test_replace_with_no_chunks_only_deletes():
    connection = FakeConnection()
    store, _ = store_with(connection)

    store.replace_tenant("acme", [])

    assert connection.executed == [(DELETE_TENANT_SQL, ("acme",))]
    assert connection.commits == 1


@pytest.mark.parametrize("fail_on", [1, 2])
def test_insert_failure_rolls_back_and_reraises(fail_on: int):
    connection = FakeConnection(fail_on_insert=fail_on)
    store, _ = store_with(connection)

    with pytest.raises(RuntimeError, match="insert failed"):
        store.replace_tenant("acme", [stored("acme", 0), stored("acme", 1)])

    assert (connection.commits, connection.rollbacks, connection.closed) == (0, 1, True)
    assert connection.inserts == fail_on


def test_mismatched_tenant_raises_before_touching_the_database():
    connection = FakeConnection()
    store, opened = store_with(connection)

    with pytest.raises(ValueError, match="globex"):
        store.replace_tenant("acme", [stored("acme", 0), stored("globex", 0)])

    assert opened == []
    assert connection.executed == []


def test_vector_literal():
    assert vector_literal([1, 0.25, -3.5]) == "[1.0,0.25,-3.5]"
    assert vector_literal([]) == "[]"


def test_importing_the_package_does_not_import_psycopg():
    code = "import sys, rag.ingest, rag.store, rag.search; print('psycopg' in sys.modules)"
    result = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, cwd=PACKAGE_ROOT, check=True)

    assert result.stdout.strip() == "False"


def fake_psycopg(monkeypatch) -> list:
    calls = []
    fake = types.ModuleType("psycopg")
    fake.connect = lambda dsn, **kwargs: calls.append((dsn, kwargs)) or "connection"
    monkeypatch.setitem(sys.modules, "psycopg", fake)
    return calls


def test_connect_postgres_uses_psycopg(monkeypatch):
    calls = fake_psycopg(monkeypatch)

    assert connect_postgres("postgresql://u:p@h/db") == "connection"
    assert calls == [("postgresql://u:p@h/db", {"connect_timeout": 5})]


def test_connect_postgres_passes_timeouts(monkeypatch):
    calls = fake_psycopg(monkeypatch)

    connect_postgres("postgresql://u:p@h/db", connect_timeout_s=3, statement_timeout_ms=5000)

    assert calls == [("postgresql://u:p@h/db", {"connect_timeout": 3, "options": "-c statement_timeout=5000"})]


ROW = ("acme", "fees", 2, "Acme Fees", "Foreign-currency fee", "acme/fees.md", "A fee of 2.5%; DROP TABLE x;")


def search_store_with(connection: RecordingConnection) -> tuple[PostgresSearchStore, list[int]]:
    opened = []

    def connect():
        opened.append(1)
        return connection

    return PostgresSearchStore(connect), opened


def test_search_store_queries_are_tenant_parameterised():
    connection = RecordingConnection(rows=[ROW])
    store, opened = search_store_with(connection)

    lexical = store.lexical_candidates("acme")
    connection.rows = [ROW + (0.83,)]
    vector = store.vector_candidates("acme", [0.5, -1.0], "voyage-3.5", 20)

    assert opened == [1, 1]
    assert connection.executed == [
        (LEXICAL_CANDIDATES_SQL, ("acme",)),
        (VECTOR_CANDIDATES_SQL, ("[0.5,-1.0]", "acme", "voyage-3.5", "[0.5,-1.0]", 20)),
    ]
    assert LEXICAL_CANDIDATES_SQL == (
        "SELECT tenant_id, document_id, chunk_index, title, section, source_path, content "
        "FROM policy_chunks WHERE tenant_id = %s"
    )
    assert "WHERE tenant_id = %s AND embedding_model = %s" in VECTOR_CANDIDATES_SQL
    assert "ORDER BY embedding OPERATOR(public.<=>) %s::public.vector LIMIT %s" in VECTOR_CANDIDATES_SQL
    for sql, _ in connection.executed:
        assert "acme" not in sql and "voyage" not in sql
        assert sql.lstrip().upper().startswith("SELECT")
    assert lexical == [CandidateChunk(*ROW)]
    assert vector == [CandidateChunk(*ROW, similarity=0.83)]
    assert connection.commits == 0 and connection.closed
    assert all(cursor.closed for cursor in connection.cursors)


def test_vector_candidates_reads_similarity():
    connection = RecordingConnection(rows=[ROW + (0.91,), ROW[:2] + (3,) + ROW[3:] + (None,)])
    store, _ = search_store_with(connection)

    vector = store.vector_candidates("acme", [0.5, -1.0], "voyage-3.5", 20)

    assert [candidate.similarity for candidate in vector] == [0.91, None]
    assert VECTOR_CANDIDATES_SQL.startswith(
        "SELECT tenant_id, document_id, chunk_index, title, section, source_path, content, "
        "1 - (embedding OPERATOR(public.<=>) %s::public.vector) AS similarity FROM policy_chunks "
    )
    # The query vector is bound twice (similarity and ordering), never inlined.
    sql, params = connection.executed[0]
    assert sql.count("%s") == len(params) == 5
    assert "0.5" not in sql
    assert params[0] == params[3] == "[0.5,-1.0]"


@pytest.mark.parametrize("value", [float("nan"), float("inf")])
def test_vector_candidates_non_finite_similarity_is_none(value):
    store, _ = search_store_with(RecordingConnection(rows=[ROW + (value,)]))

    [candidate] = store.vector_candidates("acme", [0.0, 0.0], "m", 5)

    assert candidate.similarity is None


def test_lexical_candidates_have_no_similarity():
    store, _ = search_store_with(RecordingConnection(rows=[ROW]))

    [candidate] = store.lexical_candidates("acme")

    assert candidate.similarity is None


def test_search_store_closes_connection_on_failure():
    connection = RecordingConnection(fail=RuntimeError("canceling statement due to statement timeout"))
    store, _ = search_store_with(connection)

    with pytest.raises(RuntimeError, match="statement timeout"):
        store.lexical_candidates("acme")

    assert connection.closed
    assert all(cursor.closed for cursor in connection.cursors)


def test_search_store_with_no_rows_returns_empty_list():
    store, _ = search_store_with(RecordingConnection(rows=[]))

    assert store.lexical_candidates("acme") == []
    assert store.vector_candidates("acme", [1.0], "m", 5) == []
