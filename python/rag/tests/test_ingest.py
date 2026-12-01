from datetime import datetime, timezone
from pathlib import Path

import pytest

from rag.chunking import chunk_document, embedding_text
from rag.corpus import CorpusError, load_tenant
from rag.embedding import EmbeddingError
from rag.ingest import IngestResult, ingest_tenant
from support import FakeEmbedder, FakeStore, write_doc

NOW = datetime(2026, 12, 1, 12, 0, tzinfo=timezone.utc)
OLD_ROWS = ["previous acme rows"]


def test_ingest_stores_all_chunks(corpus: Path):
    embedder, store = FakeEmbedder(), FakeStore()
    store.rows["globex"] = ["globex rows"]

    result = ingest_tenant(corpus, "acme", embedder, store, now=lambda: NOW)

    expected = [c for d in load_tenant(corpus, "acme") for c in chunk_document(d)]
    assert result == IngestResult(tenant_id="acme", documents=2, chunks=len(expected))
    assert store.calls == ["acme"]
    stored = store.rows["acme"]
    assert [s.chunk for s in stored] == expected
    assert all(s.chunk.tenant_id == "acme" for s in stored)
    assert embedder.calls == [[embedding_text(c) for c in expected]]
    assert [s.embedding for s in stored] == [[float(len(embedding_text(c))), float(i), 1.0, 1.0] for i, c in enumerate(expected)]
    assert {s.embedding_model for s in stored} == {"fake-embed"}
    assert {s.ingested_at for s in stored} == {NOW}
    assert store.rows["globex"] == ["globex rows"]


def test_max_chars_is_passed_to_the_chunker(tmp_path: Path):
    write_doc(tmp_path, "acme", "long.md", "# Long\n\n## S\n\n" + "word " * 100)

    result = ingest_tenant(tmp_path, "acme", FakeEmbedder(), FakeStore(), max_chars=100)

    assert result.chunks == 5


def test_default_timestamp_is_utc_now(corpus: Path):
    store = FakeStore()

    ingest_tenant(corpus, "acme", FakeEmbedder(), store)

    stamp = store.rows["acme"][0].ingested_at
    assert stamp.tzinfo is not None
    assert abs((datetime.now(timezone.utc) - stamp).total_seconds()) < 60


def test_embedding_failure_leaves_store_untouched(corpus: Path):
    store = FakeStore()
    store.rows["acme"] = OLD_ROWS

    with pytest.raises(EmbeddingError):
        ingest_tenant(corpus, "acme", FakeEmbedder(fail=EmbeddingError("Voyage returned HTTP 500")), store)

    assert store.calls == []
    assert store.rows["acme"] == OLD_ROWS


@pytest.mark.parametrize(
    "vectors",
    [[[0.0] * 4], [[0.0] * 3] * 5, [[float("nan")] * 4] * 5],
    ids=["wrong-count", "wrong-dimension", "non-finite"],
)
def test_invalid_embeddings_leave_store_untouched(corpus: Path, vectors):
    class BadEmbedder(FakeEmbedder):
        def embed_documents(self, texts):
            return vectors

    store = FakeStore()

    with pytest.raises(EmbeddingError):
        ingest_tenant(corpus, "acme", BadEmbedder(), store)

    assert store.calls == []


def test_corpus_error_leaves_store_untouched(corpus: Path):
    write_doc(corpus, "acme", "broken.md", "no title here\n")
    embedder, store = FakeEmbedder(), FakeStore()
    store.rows["acme"] = OLD_ROWS

    with pytest.raises(CorpusError, match="acme/broken.md"):
        ingest_tenant(corpus, "acme", embedder, store)

    assert embedder.calls == []
    assert store.calls == []
    assert store.rows["acme"] == OLD_ROWS


def test_document_without_chunkable_content_is_an_error(tmp_path: Path):
    write_doc(tmp_path, "acme", "headings.md", "# Title\n\n## Only a heading\n")
    store = FakeStore()

    with pytest.raises(CorpusError, match="acme/headings.md"):
        ingest_tenant(tmp_path, "acme", FakeEmbedder(), store)

    assert store.calls == []


def test_empty_tenant_is_an_error(tmp_path: Path):
    (tmp_path / "acme").mkdir()
    store = FakeStore()
    store.rows["acme"] = OLD_ROWS

    with pytest.raises(CorpusError, match="no documents"):
        ingest_tenant(tmp_path, "acme", FakeEmbedder(), store)

    assert store.calls == []
    assert store.rows["acme"] == OLD_ROWS


def test_store_failure_propagates(corpus: Path):
    with pytest.raises(RuntimeError, match="db down"):
        ingest_tenant(corpus, "acme", FakeEmbedder(), FakeStore(fail=RuntimeError("db down")))
