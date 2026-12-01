"""Stores chunks with their embeddings in PostgreSQL + pgvector (table policy_chunks, migration 0003)."""

from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime
from typing import Any, Callable, Protocol

from rag.chunking import Chunk

DELETE_TENANT_SQL = "DELETE FROM policy_chunks WHERE tenant_id = %s"
INSERT_CHUNK_SQL = (
    "INSERT INTO policy_chunks "
    "(tenant_id, document_id, chunk_index, title, section, source_path, content, embedding, embedding_model, ingested_at) "
    "VALUES (%s, %s, %s, %s, %s, %s, %s, %s::public.vector, %s, %s)"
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


def connect_postgres(dsn: str) -> Any:
    """Opens a psycopg connection (not autocommit). The only place psycopg is imported."""
    import psycopg

    return psycopg.connect(dsn)
