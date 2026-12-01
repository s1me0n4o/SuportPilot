"""Ingests the policy corpus: load, chunk, embed, then replace the tenant's chunks in the store.

CLI: python -m rag.ingest --policies <dir> [--tenant <slug>]
Reads RAG_DATABASE_URL and VOYAGE_API_KEY from the environment.
"""

from __future__ import annotations

import argparse
import os
import sys
import urllib.parse
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, Mapping, Sequence

from rag.chunking import chunk_document, embedding_text
from rag.corpus import CorpusError, list_tenants, load_tenant
from rag.embedding import Embedder, VoyageEmbedder, validate_vectors
from rag.store import ChunkStore, PostgresChunkStore, StoredChunk, connect_postgres

DATABASE_URL_VAR = "RAG_DATABASE_URL"
API_KEY_VAR = "VOYAGE_API_KEY"

EXIT_OK = 0
EXIT_FAILURE = 1
EXIT_USAGE = 2


@dataclass(frozen=True)
class IngestResult:
    tenant_id: str
    documents: int
    chunks: int


def _utc_now() -> datetime:
    return datetime.now(timezone.utc)


def ingest_tenant(
    root: Path,
    tenant_id: str,
    embedder: Embedder,
    store: ChunkStore,
    max_chars: int = 1200,
    now: Callable[[], datetime] = _utc_now,
) -> IngestResult:
    """Replaces the tenant's stored chunks with a fresh ingestion of its corpus.

    Everything is loaded, chunked, embedded and validated before the store is called once,
    so any failure before that leaves the stored rows unchanged.
    """
    documents = load_tenant(root, tenant_id)
    chunks = []
    for document in documents:
        document_chunks = chunk_document(document, max_chars)
        if not document_chunks:
            raise CorpusError(f"'{document.source_path}': has no content to chunk")
        chunks.extend(document_chunks)

    vectors = validate_vectors(
        embedder.embed_documents([embedding_text(chunk) for chunk in chunks]),
        len(chunks),
        embedder.dimension,
    )
    ingested_at = now()
    stored = [
        StoredChunk(chunk=chunk, embedding=vector, embedding_model=embedder.model, ingested_at=ingested_at)
        for chunk, vector in zip(chunks, vectors)
    ]
    store.replace_tenant(tenant_id, stored)
    return IngestResult(tenant_id=tenant_id, documents=len(documents), chunks=len(chunks))


def _postgres_store(dsn: str) -> ChunkStore:
    return PostgresChunkStore(lambda: connect_postgres(dsn))


def _secrets(api_key: str, dsn: str) -> list[str]:
    """Strings that must never be printed: the api key, the DSN and its password."""
    secrets = [api_key, dsn]
    try:
        password = urllib.parse.urlsplit(dsn).password
    except ValueError:
        password = None
    if password:
        secrets += [password, urllib.parse.unquote(password)]
    for part in dsn.split():
        key, _, value = part.partition("=")
        if key.strip().lower() == "password" and value:
            secrets.append(value.strip("'\""))
    return sorted({s for s in secrets if s}, key=len, reverse=True)


def _redact(message: str, secrets: list[str]) -> str:
    for secret in secrets:
        message = message.replace(secret, "***")
    return message


def main(
    argv: Sequence[str] | None = None,
    env: Mapping[str, str] = os.environ,
    *,
    make_embedder: Callable[[str], Embedder] = VoyageEmbedder,
    make_store: Callable[[str], ChunkStore] = _postgres_store,
) -> int:
    parser = argparse.ArgumentParser(prog="python -m rag.ingest", description="Ingest the policy corpus into pgvector.")
    parser.add_argument("--policies", required=True, type=Path, help="the policies folder (data/policies)")
    parser.add_argument("--tenant", help="ingest only this tenant (default: every tenant folder)")
    try:
        args = parser.parse_args(argv)
    except SystemExit as exit_:
        return EXIT_OK if exit_.code == 0 else EXIT_USAGE

    dsn = env.get(DATABASE_URL_VAR, "").strip()
    api_key = env.get(API_KEY_VAR, "").strip()
    missing = [name for name, value in ((DATABASE_URL_VAR, dsn), (API_KEY_VAR, api_key)) if not value]
    if missing:
        print(f"error: missing environment variable(s): {', '.join(missing)}", file=sys.stderr)
        return EXIT_USAGE
    if not args.policies.is_dir():
        print(f"error: policies folder '{args.policies}' does not exist", file=sys.stderr)
        return EXIT_USAGE

    secrets = _secrets(api_key, dsn)
    tenant = None
    try:
        tenants = [args.tenant] if args.tenant is not None else list_tenants(args.policies)
        if not tenants:
            raise CorpusError(f"no tenant folders under '{args.policies}'")
        embedder = make_embedder(api_key)
        store = make_store(dsn)
        for tenant in tenants:
            result = ingest_tenant(args.policies, tenant, embedder, store)
            print(f"{result.tenant_id}: {result.documents} documents, {result.chunks} chunks", file=sys.stdout)
    except Exception as error:  # corpus, embedding and database errors alike: report and fail
        where = f"tenant '{tenant}': " if tenant else ""
        print(_redact(f"error: {where}{type(error).__name__}: {error}", secrets), file=sys.stderr)
        return EXIT_FAILURE
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
