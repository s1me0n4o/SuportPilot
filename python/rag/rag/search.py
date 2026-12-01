"""Hybrid search over one tenant's policy chunks: BM25 and vector rankings fused with Reciprocal Rank Fusion.

Every result is document text and must be treated as untrusted by the caller.
"""

from __future__ import annotations

import logging
from dataclasses import dataclass
from typing import Protocol

from rag.chunking import Chunk, embedding_text
from rag.corpus import is_valid_slug
from rag.embedding import EmbeddingError, QueryEmbedder
from rag.lexical import bm25_scores

MAX_TOP_K = 20

logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class CandidateChunk:
    tenant_id: str
    document_id: str
    chunk_index: int
    title: str
    section: str
    source_path: str
    content: str
    similarity: float | None = None  # cosine similarity to the query; None for a lexical candidate


@dataclass(frozen=True)
class Citation:
    document_id: str
    title: str
    section: str
    source_path: str
    chunk_index: int


@dataclass(frozen=True)
class SearchHit:
    tenant_id: str
    citation: Citation
    content: str
    score: float  # the fused RRF score
    similarity: float | None = None  # cosine similarity of the vector candidate; None for a BM25-only hit


class SearchStore(Protocol):
    def lexical_candidates(self, tenant_id: str) -> list[CandidateChunk]: ...

    def vector_candidates(
        self, tenant_id: str, embedding: list[float], embedding_model: str, limit: int
    ) -> list[CandidateChunk]: ...


class SearchUnavailable(Exception):
    """A dependency of the search failed. `reason` is "embedding" or "store"; never holds secrets or the query."""

    REASONS = ("embedding", "store")

    def __init__(self, reason: str) -> None:
        if reason not in self.REASONS:
            raise ValueError(f"unknown reason {reason!r}")
        super().__init__(f"search unavailable: {reason}")
        self.reason = reason


def _key(candidate: CandidateChunk) -> tuple[str, int]:
    return candidate.document_id, candidate.chunk_index


def _lexical_text(candidate: CandidateChunk) -> str:
    return embedding_text(
        Chunk(
            tenant_id=candidate.tenant_id,
            document_id=candidate.document_id,
            chunk_index=candidate.chunk_index,
            title=candidate.title,
            section=candidate.section,
            source_path=candidate.source_path,
            content=candidate.content,
        )
    )


class HybridSearcher:
    def __init__(self, store: SearchStore, embedder: QueryEmbedder, candidates: int = 20, rrf_k: int = 60) -> None:
        if candidates < 1:
            raise ValueError("candidates must be positive")
        if rrf_k < 0:
            raise ValueError("rrf_k must not be negative")
        self._store = store
        self._embedder = embedder
        self.candidates = candidates
        self.rrf_k = rrf_k

    def search(self, tenant_id: str, query: str, top_k: int) -> list[SearchHit]:
        if not isinstance(tenant_id, str) or not is_valid_slug(tenant_id):
            raise ValueError("tenant_id is not a valid tenant slug")
        if not isinstance(query, str) or not query.strip():
            raise ValueError("query must not be blank")
        if isinstance(top_k, bool) or not isinstance(top_k, int) or not 1 <= top_k <= MAX_TOP_K:
            raise ValueError(f"top_k must be between 1 and {MAX_TOP_K}")

        try:
            embedding = self._embedder.embed_query(query)
        except EmbeddingError:
            raise SearchUnavailable("embedding") from None

        try:
            vector = self._store.vector_candidates(tenant_id, embedding, self._embedder.model, self.candidates)
            lexical = self._store.lexical_candidates(tenant_id)
        except Exception as error:
            logger.warning("search store failed: %s", type(error).__name__)
            raise SearchUnavailable("store") from None

        vector = self._own_tenant(tenant_id, vector)
        lexical = self._own_tenant(tenant_id, lexical)

        scores = bm25_scores(query, [_lexical_text(c) for c in lexical])
        bm25_ranked = sorted(
            (pair for pair in zip(scores, lexical) if pair[0] > 0),
            key=lambda pair: (-pair[0], _key(pair[1])),
        )[: self.candidates]

        vector_similarity: dict[tuple[str, int], float] = {}
        for candidate in vector:
            if candidate.similarity is not None:
                vector_similarity.setdefault(_key(candidate), candidate.similarity)

        fused: dict[tuple[str, int], float] = {}
        chunks: dict[tuple[str, int], CandidateChunk] = {}
        for ranking in (vector, [candidate for _, candidate in bm25_ranked]):
            seen: set[tuple[str, int]] = set()
            for candidate in ranking:
                key = _key(candidate)
                if key in seen:
                    continue
                seen.add(key)
                fused[key] = fused.get(key, 0.0) + 1.0 / (self.rrf_k + len(seen))
                chunks.setdefault(key, candidate)

        ordered = sorted(fused, key=lambda key: (-fused[key], key))[:top_k]
        return [
            SearchHit(
                tenant_id=tenant_id,
                citation=Citation(
                    document_id=chunks[key].document_id,
                    title=chunks[key].title,
                    section=chunks[key].section,
                    source_path=chunks[key].source_path,
                    chunk_index=chunks[key].chunk_index,
                ),
                content=chunks[key].content,
                score=fused[key],
                similarity=vector_similarity.get(key),
            )
            for key in ordered
        ]

    @staticmethod
    def _own_tenant(tenant_id: str, candidates: list[CandidateChunk]) -> list[CandidateChunk]:
        kept = []
        for candidate in candidates:
            if candidate.tenant_id != tenant_id:
                logger.warning(
                    "dropped a search candidate of tenant '%s' while searching tenant '%s'",
                    candidate.tenant_id,
                    tenant_id,
                )
                continue
            kept.append(candidate)
        return kept
