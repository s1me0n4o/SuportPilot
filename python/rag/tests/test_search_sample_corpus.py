"""Hybrid search over the real sample corpus, with every vector equal so that only BM25 discriminates."""

import pytest

from rag.chunking import chunk_document
from rag.corpus import list_tenants, load_tenant
from rag.search import CandidateChunk, HybridSearcher
from support import POLICIES, FakeQueryEmbedder, FakeSearchStore

CONSTANT = [1.0, 1.0, 1.0]


@pytest.fixture(scope="module")
def searcher() -> HybridSearcher:
    store = FakeSearchStore()
    for tenant in list_tenants(POLICIES):
        for doc in load_tenant(POLICIES, tenant):
            for c in chunk_document(doc):
                chunk = CandidateChunk(c.tenant_id, c.document_id, c.chunk_index, c.title, c.section, c.source_path, c.content)
                store.add(chunk, CONSTANT)
    return HybridSearcher(store, FakeQueryEmbedder(CONSTANT))


def test_acme_foreign_currency_fee_comes_first(searcher: HybridSearcher):
    hits = searcher.search("acme", "foreign-currency fee", 5)

    top = hits[0]
    assert f"{top.citation.source_path}#{top.citation.section}" == "acme/fees.md#Foreign-currency fee"
    assert "2.5%" in top.content
    assert all(hit.tenant_id == "acme" and hit.citation.source_path.startswith("acme/") for hit in hits)


def test_globex_gets_only_globex_sources(searcher: HybridSearcher):
    hits = searcher.search("globex", "foreign-currency fee", 20)

    assert hits
    assert all(hit.tenant_id == "globex" and hit.citation.source_path.startswith("globex/") for hit in hits)
    top = hits[0]
    assert f"{top.citation.source_path}#{top.citation.section}" == "globex/fees.md#Foreign-currency fee"
    assert "3.5%" in top.content
    assert all("2.5%" not in hit.content for hit in hits)

