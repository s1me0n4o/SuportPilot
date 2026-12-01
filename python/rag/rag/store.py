"""Stores chunks with their embeddings in PostgreSQL + pgvector (table policy_chunks, migration 0003)."""

from __future__ import annotations

import math
from dataclasses import dataclass
from datetime import datetime
from typing import Any, Callable, Protocol

from rag.chunking import Chunk
from rag.search import CandidateChunk

DELETE_TENANT_SQL = "DELETE FROM policy_chunks WHERE tenant_id = %s"
INSERT_CHUNK_SQL = (
    "INSERT INTO policy_chunks "
    "(tenant_id, document_id, chunk_index, title, section, source_path, content, embedding, embedding_model, ingested_at) "
    "VALUES (%s, %s, %s, %s, %s, %s, %s, %s::public.vector, %s, %s)"
)
_CANDIDATE_COLUMNS = "tenant_id, document_id, chunk_index, title, section, source_path, content"
LEXICAL_CANDIDATES_SQL = f"SELECT {_CANDIDATE_COLUMNS} FROM policy_chunks WHERE tenant_id = %s"
VECTOR_CANDIDATES_SQL = (
    f"SELECT {_CANDIDATE_COLUMNS}, 1 - (embedding OPERATOR(public.<=>) %s::public.vector) AS similarity "
    "FROM policy_chunks "
    "WHERE tenant_id = %s AND embedding_model = %s "
    "ORDER BY embedding OPERATOR(public.<=>) %s::public.vector LIMIT %s"
)


@dataclass(frozen=True)
class StoredChunk:
    chunk: Chunk
    embedding: list[float]
    embedding_model: str
    ingested_at: datetime


class ChunkStore(Protocol):
    def replace_tenant(self, tenant_id: str, chunks: list[StoredChunk]) -> None: ...


def vector_literal(embedding: list[float]) -> str:
    """The pgvector text form, '[x,y,...]'."""
    return "[" + ",".join(repr(float(value)) for value in embedding) + "]"


class PostgresChunkStore:
    """Replaces one tenant's chunks in a single transaction. `connect` returns a new DB-API connection."""

    def __init__(self, connect: Callable[[], Any]) -> None:
        self._connect = connect

    def replace_tenant(self, tenant_id: str, chunks: list[StoredChunk]) -> None:
        for stored in chunks:
            if stored.chunk.tenant_id != tenant_id:
                raise ValueError(
                    f"chunk {stored.chunk.source_path}#{stored.chunk.chunk_index} belongs to tenant "
                    f"'{stored.chunk.tenant_id}', not '{tenant_id}'"
                )

        connection = self._connect()
        try:
            cursor = connection.cursor()
            try:
                cursor.execute(DELETE_TENANT_SQL, (tenant_id,))
                for stored in chunks:
                    chunk = stored.chunk
                    cursor.execute(
                        INSERT_CHUNK_SQL,
                        (
                            chunk.tenant_id,
                            chunk.document_id,
                            chunk.chunk_index,
                            chunk.title,
                            chunk.section,
                            chunk.source_path,
                            chunk.content,
                            vector_literal(stored.embedding),
                            stored.embedding_model,
                            stored.ingested_at,
                        ),
                    )
            finally:
                cursor.close()
            connection.commit()
        except BaseException:
            connection.rollback()
            raise
        finally:
            connection.close()


class PostgresSearchStore:
    """Read-only candidate queries for hybrid search. One connection per call; every value is a bound parameter."""

    def __init__(self, connect: Callable[[], Any]) -> None:
        self._connect = connect

    def lexical_candidates(self, tenant_id: str) -> list[CandidateChunk]:
        return self._query(LEXICAL_CANDIDATES_SQL, (tenant_id,), with_similarity=False)

    def vector_candidates(
        self, tenant_id: str, embedding: list[float], embedding_model: str, limit: int
    ) -> list[CandidateChunk]:
        literal = vector_literal(embedding)
        return self._query(
            VECTOR_CANDIDATES_SQL, (literal, tenant_id, embedding_model, literal, limit), with_similarity=True
        )

    def _query(self, sql: str, params: tuple, *, with_similarity: bool) -> list[CandidateChunk]:
        connection = self._connect()
        try:
            cursor = connection.cursor()
            try:
                cursor.execute(sql, params)
                rows = cursor.fetchall()
            finally:
                cursor.close()
            connection.rollback()
        finally:
            connection.close()
        return [
            CandidateChunk(
                tenant_id=row[0],
                document_id=row[1],
                chunk_index=row[2],
                title=row[3],
                section=row[4],
                source_path=row[5],
                content=row[6],
                similarity=_similarity(row[7]) if with_similarity else None,
            )
            for row in rows
        ]


def _similarity(value: Any) -> float | None:
    """The cosine similarity as a float; None when missing or not finite (a zero vector has no direction)."""
    if value is None:
        return None
    similarity = float(value)
    return similarity if math.isfinite(similarity) else None


def connect_postgres(dsn: str, *, connect_timeout_s: int = 5, statement_timeout_ms: int | None = None) -> Any:
    """Opens a psycopg connection (not autocommit). The only place psycopg is imported."""
    import psycopg

    kwargs: dict[str, Any] = {"connect_timeout": connect_timeout_s}
    if statement_timeout_ms is not None:
        kwargs["options"] = f"-c statement_timeout={int(statement_timeout_ms)}"
    return psycopg.connect(dsn, **kwargs)
