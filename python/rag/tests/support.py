"""Shared test helpers: repo paths, corpus writers and fakes for the embedder, the stores and DB-API connections."""

import math
from dataclasses import replace
from pathlib import Path

from rag.search import CandidateChunk

REPO_ROOT = Path(__file__).resolve().parents[3]
POLICIES = REPO_ROOT / "data" / "policies"
EVAL_CASES = REPO_ROOT / "python" / "evals" / "cases"


def write_doc(root: Path, tenant: str, name: str, text: str | bytes) -> Path:
    folder = root / tenant
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / name
    if isinstance(text, bytes):
        path.write_bytes(text)
    else:
        path.write_text(text, encoding="utf-8", newline="\n")
    return path


VALID_DOC = "# Fees\n\nIntro text.\n\n## Service fee\n\nTen percent.\n"


class FakeEmbedder:
    """Deterministic embeddings: [len(text), position in the call, 1.0, ...]. Can be told to fail."""

    def __init__(self, dimension: int = 4, model: str = "fake-embed", fail: Exception | None = None):
        self.model = model
        self.dimension = dimension
        self.fail = fail
        self.calls: list[list[str]] = []

    def embed_documents(self, texts: list[str]) -> list[list[float]]:
        self.calls.append(list(texts))
        if self.fail is not None:
            raise self.fail
        return [[float(len(t)), float(i)] + [1.0] * (self.dimension - 2) for i, t in enumerate(texts)]


class FakeStore:
    """In-memory ChunkStore keyed by tenant."""

    def __init__(self, fail: Exception | None = None):
        self.rows: dict[str, list] = {}
        self.calls: list[str] = []
        self.fail = fail

    def replace_tenant(self, tenant_id: str, chunks: list) -> None:
        self.calls.append(tenant_id)
        if self.fail is not None:
            raise self.fail
        self.rows[tenant_id] = list(chunks)


class FakeQueryEmbedder:
    """Returns a fixed vector, or vectors[query] when given a mapping. Can be told to fail."""

    def __init__(self, vector=None, vectors: dict | None = None, dimension: int = 3, model: str = "fake-embed",
                 fail: Exception | None = None):
        self.model = model
        self.dimension = dimension
        self.vector = list(vector) if vector is not None else [1.0] * dimension
        self.vectors = vectors or {}
        self.fail = fail
        self.calls: list[str] = []

    def embed_query(self, text: str) -> list[float]:
        self.calls.append(text)
        if self.fail is not None:
            raise self.fail
        return list(self.vectors.get(text, self.vector))


def candidate(tenant: str, document: str, index: int, content: str = "text", title: str = "Title",
              section: str = "Section") -> CandidateChunk:
    return CandidateChunk(tenant, document, index, title, section, f"{tenant}/{document}.md", content)


def cosine(a: list[float], b: list[float]) -> float:
    norm = math.sqrt(sum(x * x for x in a)) * math.sqrt(sum(y * y for y in b))
    return sum(x * y for x, y in zip(a, b)) / norm if norm else 0.0


class FakeSearchStore:
    """In-memory SearchStore: vector candidates by cosine similarity (ties by document, chunk index).

    `leak` rows are returned for every tenant, as a buggy store would; `fail` raises on every call.
    """

    def __init__(self, fail: Exception | None = None):
        self.rows: list[tuple[CandidateChunk, list[float], str]] = []
        self.leak: list[CandidateChunk] = []
        self.fail = fail
        self.lexical_calls: list[str] = []
        self.vector_calls: list[tuple[str, list[float], str, int]] = []

    def add(self, chunk: CandidateChunk, embedding: list[float], model: str = "fake-embed") -> None:
        self.rows.append((chunk, list(embedding), model))

    def lexical_candidates(self, tenant_id: str) -> list[CandidateChunk]:
        self.lexical_calls.append(tenant_id)
        if self.fail is not None:
            raise self.fail
        return [chunk for chunk, _, _ in self.rows if chunk.tenant_id == tenant_id] + list(self.leak)

    def vector_candidates(self, tenant_id: str, embedding: list[float], embedding_model: str, limit: int):
        self.vector_calls.append((tenant_id, list(embedding), embedding_model, limit))
        if self.fail is not None:
            raise self.fail
        rows = [
            (chunk, vector) for chunk, vector, model in self.rows
            if chunk.tenant_id == tenant_id and model == embedding_model
        ]
        rows.sort(key=lambda row: (-cosine(row[1], embedding), row[0].document_id, row[0].chunk_index))
        return list(self.leak) + [
            replace(chunk, similarity=cosine(vector, embedding)) for chunk, vector in rows[:limit]
        ]


class RecordingCursor:
    def __init__(self, connection: "RecordingConnection"):
        self.connection = connection
        self.closed = False

    def execute(self, sql, params=None):
        self.connection.executed.append((sql, params))
        if self.connection.fail is not None:
            raise self.connection.fail

    def fetchall(self):
        return list(self.connection.rows)

    def close(self):
        self.closed = True


class RecordingConnection:
    """A DB-API connection that records execute calls and answers every query with `rows`."""

    def __init__(self, rows=(), fail: Exception | None = None):
        self.rows = list(rows)
        self.fail = fail
        self.executed: list[tuple[str, tuple]] = []
        self.cursors: list[RecordingCursor] = []
        self.commits = 0
        self.rollbacks = 0
        self.closed = False

    def cursor(self):
        cursor = RecordingCursor(self)
        self.cursors.append(cursor)
        return cursor

    def commit(self):
        self.commits += 1

    def rollback(self):
        self.rollbacks += 1

    def close(self):
        self.closed = True
