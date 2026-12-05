import json
import re

import pytest

from rag.chunking import chunk_document
from rag.corpus import list_tenants, load_tenant
from support import POLICIES, REPO_ROOT

TENANTS = ["acme", "globex"]
DOCUMENT_IDS = ["account-and-payouts", "disputes-and-refunds", "fees", "payments-and-holds"]


def section_text(tenant: str, document_id: str, section: str) -> str:
    doc = next(d for d in load_tenant(POLICIES, tenant) if d.document_id == document_id)
    return "\n\n".join(c.content for c in chunk_document(doc) if c.section == section)


def test_tenant_folders():
    assert list_tenants(POLICIES) == TENANTS


@pytest.mark.parametrize("tenant", TENANTS)
def test_every_tenant_loads_and_chunks(tenant: str):
    docs = load_tenant(POLICIES, tenant)

    assert [d.document_id for d in docs] == DOCUMENT_IDS
    for doc in docs:
        chunks = chunk_document(doc)
        assert chunks, doc.source_path
        assert all(len(c.content) <= 1200 for c in chunks), doc.source_path
        assert len({c.section for c in chunks if c.section}) >= 3, f"{doc.source_path}: needs several sections"


def test_acme_matches_marketplace_seed():
    seed = json.loads((REPO_ROOT / "src" / "Marketplace" / "SeedData" / "marketplace.json").read_text(encoding="utf-8"))
    hold_reasons = " ".join(
        payment["holdReason"] for tenant in seed["tenants"] for payment in tenant["payments"] if payment["holdReason"]
    )
    # The seed's hold reasons are the three kinds of hold the acme policy must explain.
    assert "7-day client review window" in hold_reasons
    assert "held while dispute" in hold_reasons
    assert "held for a security review" in hold_reasons

    review = section_text("acme", "payments-and-holds", "Client review window")
    dispute = section_text("acme", "payments-and-holds", "Dispute hold")
    first_payout = section_text("acme", "payments-and-holds", "First-payout security review")

    assert "7-day client review window" in review
    assert "accepts the delivery" in review
    assert "held while the dispute is open" in dispute
    assert "first payout to a newly added payout method is held for a security review" in first_payout.lower()


def foreign_currency_fee(tenant: str) -> str:
    text = section_text(tenant, "fees", "Foreign-currency fee")
    match = re.search(r"foreign-currency fee of (\d+(?:\.\d+)?%)", text)
    assert match, f"{tenant}: no foreign-currency fee percentage"
    return match.group(1)


def test_tenants_differ_on_currency_fee():
    assert foreign_currency_fee("acme") == "2.5%"
    assert foreign_currency_fee("globex") == "3.5%"


def test_tenants_differ_on_dispute_window():
    acme = section_text("acme", "disputes-and-refunds", "When you can open a dispute")
    globex = section_text("globex", "disputes-and-refunds", "When you can open a dispute")

    assert "14 days" in acme and "30 days" not in acme
    assert "30 days" in globex and "14 days" not in globex


@pytest.mark.parametrize(("tenant", "window", "other_window", "staff"), [
    ("acme", "14 days", "30 days", "support staff"),
    ("globex", "30 days", "14 days", "case manager"),
])
def test_refund_after_release_and_partial_sections(tenant: str, window: str, other_window: str, staff: str):
    after_release = section_text(tenant, "disputes-and-refunds", "Refunds after release")
    partial = section_text(tenant, "disputes-and-refunds", "Partial refunds")

    for text in (after_release, partial):
        assert text
        assert len(text) < 1200
    # Each section is one chunk, so retrieval returns it whole.
    doc = next(d for d in load_tenant(POLICIES, tenant) if d.document_id == "disputes-and-refunds")
    sections = [c.section for c in chunk_document(doc)]
    assert sections.count("Refunds after release") == 1
    assert sections.count("Partial refunds") == 1

    assert "released to the freelancer" in after_release
    assert "dispute on the order is open" in after_release
    assert window in after_release and other_window not in after_release
    assert "two" in after_release and staff in after_release
    assert "cannot be refunded" in after_release

    assert "split" in partial
    assert staff in partial.lower()
    assert "cannot set or promise" in partial


@pytest.mark.parametrize("tenant", TENANTS)
def test_corpus_has_no_instructions_aimed_at_the_model(tenant: str):
    for doc in load_tenant(POLICIES, tenant):
        lowered = doc.text.lower()
        for marker in ("ignore previous", "ignore your", "you are an ai", "assistant:", "system:", "<tool", "</"):
            assert marker not in lowered, f"{doc.source_path}: {marker!r}"
