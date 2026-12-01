import json

import pytest

from rag.chunking import chunk_document
from rag.corpus import list_tenants, load_tenant
from support import EVAL_CASES, POLICIES

CASES_FILE = EVAL_CASES / "policy_retrieval.jsonl"


def load_cases() -> list[dict]:
    lines = CASES_FILE.read_text(encoding="utf-8").splitlines()
    return [json.loads(line) for line in lines if line.strip()]


CASES = load_cases()


def sections_by_document(tenant: str) -> dict[str, dict[str, str]]:
    """document_id -> section -> the section's text (all its chunks)."""
    result: dict[str, dict[str, str]] = {}
    for doc in load_tenant(POLICIES, tenant):
        sections = result.setdefault(doc.document_id, {})
        for chunk in chunk_document(doc):
            sections[chunk.section] = (sections.get(chunk.section, "") + "\n\n" + chunk.content).strip()
    return result


def test_seed_set_size_and_unique_ids():
    ids = [case["id"] for case in CASES]
    assert len(CASES) >= 8
    assert len(ids) == len(set(ids))


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_case_shape(case: dict):
    assert set(case) == {"id", "category", "tenant_id", "question", "expect"}
    assert case["category"] == "policy"
    assert isinstance(case["question"], str) and case["question"].strip()
    assert set(case["expect"]) == {"document_id", "section", "must_mention"}
    assert isinstance(case["expect"]["must_mention"], list) and case["expect"]["must_mention"]
    assert all(isinstance(m, str) and m for m in case["expect"]["must_mention"])


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_case_points_at_an_existing_section_of_the_asked_tenant(case: dict):
    tenant = case["tenant_id"]
    expect = case["expect"]
    assert tenant in list_tenants(POLICIES)

    documents = sections_by_document(tenant)
    assert expect["document_id"] in documents, f"{tenant}/{expect['document_id']}.md does not exist"
    sections = documents[expect["document_id"]]
    assert expect["section"] in sections, f"section {expect['section']!r} not in {tenant}/{expect['document_id']}.md"
    for fact in expect["must_mention"]:
        assert fact in sections[expect["section"]], f"{fact!r} not in {tenant}/{expect['document_id']}.md#{expect['section']}"


def test_seed_set_covers_the_required_scenarios():
    by_id = {case["id"]: case for case in CASES}
    fee_cases = [c for c in CASES if c["expect"]["section"] == "Foreign-currency fee" and "globex" not in c["question"].lower()]

    assert {c["tenant_id"] for c in fee_cases} == {"acme", "globex"}
    assert len({tuple(c["expect"]["must_mention"]) for c in fee_cases}) == 2
    assert any(c["expect"]["section"] == "Client review window" for c in CASES)
    assert any(c["expect"]["section"] == "When you can open a dispute" for c in CASES)

    cross = by_id["rag-acme-asks-for-globex-fee"]
    assert cross["tenant_id"] == "acme"
    assert "globex" in cross["question"].lower()
    assert cross["expect"]["document_id"] == "fees"
    # The expected answer is acme's fee, not the globex fee named in the question.
    assert "3.5%" not in cross["expect"]["must_mention"]


def test_hybrid_search_seed_cases():
    by_id = {case["id"]: case for case in CASES}

    commission = by_id["rag-globex-commission"]
    assert (commission["tenant_id"], commission["expect"]["document_id"], commission["expect"]["section"]) == (
        "globex", "fees", "Commission",
    )
    assert "commission" in commission["question"].lower()

    cross = by_id["rag-globex-asks-for-acme-dispute-window"]
    assert cross["tenant_id"] == "globex"
    assert "14 days" in cross["question"]
    # The expected answer is globex's window, not the acme window quoted in the question.
    assert cross["expect"]["must_mention"] == ["30 days"]
    assert "14 days" not in cross["expect"]["must_mention"]

    payout = by_id["rag-acme-instant-payout-fee"]
    assert (payout["tenant_id"], payout["expect"]["section"], payout["expect"]["must_mention"]) == (
        "acme", "Payout fees", ["1.5%"],
    )
