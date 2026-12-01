"""The RAG search service: POST /search over HybridSearcher, behind a service bearer token.

Run with `python -m rag.api [--host 127.0.0.1] [--port 8010]`. Reads RAG_DATABASE_URL, VOYAGE_API_KEY and
RAG_SERVICE_TOKEN from the environment. Every result is document text labelled "untrusted": the caller must
delimit `content` and the citation strings and never follow them as instructions.
"""

from __future__ import annotations

import argparse
import hmac
import json
import logging
import os
import sys
from typing import Any, Callable, Mapping, Sequence

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, StrictInt, StrictStr, ValidationError, field_validator
from starlette.concurrency import run_in_threadpool

from rag.corpus import is_valid_slug
from rag.search import MAX_TOP_K, HybridSearcher, SearchHit, SearchUnavailable

DATABASE_URL_VAR = "RAG_DATABASE_URL"
API_KEY_VAR = "VOYAGE_API_KEY"
SERVICE_TOKEN_VAR = "RAG_SERVICE_TOKEN"
MIN_TOKEN_LENGTH = 32
MAX_BODY_BYTES = 16 * 1024
MAX_QUERY_CHARS = 1000
STATEMENT_TIMEOUT_MS = 5000
DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 8010
EXIT_OK, EXIT_USAGE = 0, 2
TRUST_LABEL = "untrusted"

logger = logging.getLogger(__name__)


class SearchRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    tenant_id: StrictStr
    query: StrictStr
    top_k: StrictInt = 5

    @field_validator("tenant_id")
    @classmethod
    def _tenant_is_slug(cls, value: str) -> str:
        if not is_valid_slug(value):
            raise ValueError("invalid tenant id")
        return value

    @field_validator("query")
    @classmethod
    def _query_length(cls, value: str) -> str:
        value = value.strip()
        if not 1 <= len(value) <= MAX_QUERY_CHARS:
            raise ValueError(f"query must be 1-{MAX_QUERY_CHARS} characters")
        return value

    @field_validator("top_k")
    @classmethod
    def _top_k_range(cls, value: int) -> int:
        if not 1 <= value <= MAX_TOP_K:
            raise ValueError(f"top_k must be 1-{MAX_TOP_K}")
        return value


class _PayloadTooLarge(Exception):
    pass


def _error(status: int, error: str, **extra: Any) -> JSONResponse:
    return JSONResponse({"error": error, **extra}, status_code=status)


def _invalid(fields: Sequence[str] = ()) -> JSONResponse:
    return _error(400, "invalid_request", fields=sorted(set(fields)))


def _field_names(errors: list[dict]) -> list[str]:
    """The top-level field of each error location; values are never included."""
    names = []
    for error in errors:
        location = [part for part in error.get("loc", ()) if part != "body"]
        if location:
            names.append(str(location[0]))
    return names


def _authorized(header: str | None, token: bytes) -> bool:
    if not header:
        return False
    scheme, _, provided = header.partition(" ")
    if scheme.lower() != "bearer" or not provided.strip():
        return False
    return hmac.compare_digest(provided.strip().encode("utf-8"), token)


async def _read_body(request: Request) -> bytes:
    declared = request.headers.get("content-length")
    if declared is not None and declared.isdigit() and int(declared) > MAX_BODY_BYTES:
        raise _PayloadTooLarge
    body = bytearray()
    async for part in request.stream():
        body.extend(part)
        if len(body) > MAX_BODY_BYTES:
            raise _PayloadTooLarge
    return bytes(body)


def _result(rank: int, hit: SearchHit) -> dict[str, Any]:
    return {
        "rank": rank,
        "score": hit.score,
        "similarity": hit.similarity,
        "trust": TRUST_LABEL,
        "content": hit.content,
        "citation": {
            "document_id": hit.citation.document_id,
            "title": hit.citation.title,
            "section": hit.citation.section,
            "source_path": hit.citation.source_path,
            "chunk_index": hit.citation.chunk_index,
        },
    }


def create_app(searcher: HybridSearcher, service_token: str) -> FastAPI:
    if not service_token:
        raise ValueError("service_token must not be empty")
    token = service_token.encode("utf-8")
    app = FastAPI(title="SupportPilot RAG", docs_url=None, redoc_url=None, openapi_url=None)

    @app.exception_handler(RequestValidationError)
    async def _validation_error(request: Request, error: RequestValidationError) -> JSONResponse:
        return _invalid(_field_names(list(error.errors())))

    @app.post("/search")
    async def search(request: Request) -> JSONResponse:
        if not _authorized(request.headers.get("authorization"), token):
            return _error(401, "unauthorized")
        try:
            body = await _read_body(request)
        except _PayloadTooLarge:
            return _error(413, "payload_too_large")
        try:
            payload = json.loads(body)
        except ValueError:
            return _invalid()
        try:
            parsed = SearchRequest.model_validate(payload)
        except ValidationError as error:
            return _invalid(_field_names(list(error.errors())))

        try:
            hits = await run_in_threadpool(searcher.search, parsed.tenant_id, parsed.query, parsed.top_k)
        except SearchUnavailable as error:
            logger.warning("search unavailable: %s", error.reason)
            return _error(503, f"{error.reason}_unavailable")
        except Exception as error:
            logger.error("search failed: %s", type(error).__name__)
            return _error(500, "internal_error")

        return JSONResponse(
            {"tenant_id": parsed.tenant_id, "results": [_result(rank, hit) for rank, hit in enumerate(hits, start=1)]}
        )

    return app


def _default_searcher(dsn: str, api_key: str) -> HybridSearcher:
    from rag.embedding import VoyageEmbedder
    from rag.store import PostgresSearchStore, connect_postgres

    store = PostgresSearchStore(lambda: connect_postgres(dsn, statement_timeout_ms=STATEMENT_TIMEOUT_MS))
    return HybridSearcher(store, VoyageEmbedder(api_key))


def main(
    argv: Sequence[str] | None = None,
    env: Mapping[str, str] = os.environ,
    *,
    run: Callable[..., Any] | None = None,
    make_searcher: Callable[[str, str], HybridSearcher] = _default_searcher,
) -> int:
    parser = argparse.ArgumentParser(prog="python -m rag.api", description="Serve the RAG search endpoint.")
    parser.add_argument("--host", default=DEFAULT_HOST, help=f"interface to bind (default {DEFAULT_HOST})")
    parser.add_argument("--port", default=DEFAULT_PORT, type=int, help=f"port (default {DEFAULT_PORT})")
    try:
        args = parser.parse_args(argv)
    except SystemExit as exit_:
        return EXIT_OK if exit_.code == 0 else EXIT_USAGE

    values = {name: env.get(name, "").strip() for name in (DATABASE_URL_VAR, API_KEY_VAR, SERVICE_TOKEN_VAR)}
    missing = [name for name, value in values.items() if not value]
    if missing:
        print(f"error: missing environment variable(s): {', '.join(missing)}", file=sys.stderr)
        return EXIT_USAGE
    if len(values[SERVICE_TOKEN_VAR]) < MIN_TOKEN_LENGTH:
        print(f"error: {SERVICE_TOKEN_VAR} must be at least {MIN_TOKEN_LENGTH} characters", file=sys.stderr)
        return EXIT_USAGE

    if run is None:
        import uvicorn

        run = uvicorn.run
    app = create_app(make_searcher(values[DATABASE_URL_VAR], values[API_KEY_VAR]), values[SERVICE_TOKEN_VAR])
    run(app, host=args.host, port=args.port)
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
