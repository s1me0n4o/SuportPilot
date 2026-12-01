import pytest

from rag.chunking import Chunk, chunk_document, embedding_text
from rag.corpus import PolicyDocument


def doc(text: str) -> PolicyDocument:
    return PolicyDocument(tenant_id="acme", document_id="fees", title="Fees", source_path="acme/fees.md", text=text)


def test_splits_by_section_and_carries_metadata():
    chunks = chunk_document(doc("# Fees\n\nIntro.\n\n## Service fee\n\nTen percent.\n\n## Payout fees\n\nFree.\n"))

    assert chunks == [
        Chunk("acme", "fees", 0, "Fees", "", "acme/fees.md", "Intro."),
        Chunk("acme", "fees", 1, "Fees", "Service fee", "acme/fees.md", "Ten percent."),
        Chunk("acme", "fees", 2, "Fees", "Payout fees", "acme/fees.md", "Free."),
    ]


def test_blank_intro_is_dropped():
    chunks = chunk_document(doc("# Fees\n\n\n## Service fee\n\nTen percent.\n"))

    assert [(c.chunk_index, c.section) for c in chunks] == [(0, "Service fee")]


def test_section_without_content_produces_no_chunk():
    chunks = chunk_document(doc("# Fees\n\n## Empty\n\n## Full\n\nText.\n"))

    assert [(c.chunk_index, c.section) for c in chunks] == [(0, "Full")]


def test_deeper_headings_stay_in_the_section():
    chunks = chunk_document(doc("# Fees\n\n## Service fee\n\n### Details\n\nTen percent.\n"))

    assert [c.content for c in chunks] == ["### Details\n\nTen percent."]


def test_packs_paragraphs_up_to_max_chars():
    a, b, c = "a" * 60, "b" * 30, "c" * 50
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{a}\n\n{b}\n\n{c}\n"), max_chars=100)

    # a + "\n\n" + b = 92 fits; adding c would be 144.
    assert [ch.content for ch in chunks] == [f"{a}\n\n{b}", c]
    assert [ch.chunk_index for ch in chunks] == [0, 1]


def test_paragraph_of_exactly_max_chars_is_one_chunk():
    text = "x" * 100
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{text}\n"), max_chars=100)

    assert [c.content for c in chunks] == [text]


def test_chunks_do_not_span_sections():
    chunks = chunk_document(doc("# Fees\n\n## A\n\nshort a\n\n## B\n\nshort b\n"), max_chars=1000)

    assert [(c.section, c.content) for c in chunks] == [("A", "short a"), ("B", "short b")]


def test_long_paragraph_is_split_at_last_whitespace_before_limit():
    words = " ".join(["word"] * 50)  # 249 chars
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{words}\n"), max_chars=100)

    assert all(len(c.content) <= 100 for c in chunks)
    assert all(not c.content.startswith(" ") and not c.content.endswith(" ") for c in chunks)
    assert all(set(c.content.split(" ")) == {"word"} for c in chunks)
    assert " ".join(c.content for c in chunks) == words
    assert len(chunks[0].content) == 99  # 20 words; a 21st would end at 104


def test_long_paragraph_without_whitespace_is_hard_cut():
    text = "x" * 250
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{text}\n"), max_chars=100)

    assert [len(c.content) for c in chunks] == [100, 100, 50]
    assert [c.chunk_index for c in chunks] == [0, 1, 2]


def test_split_pieces_are_packed_with_following_paragraphs():
    long = "x" * 150
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{long}\n\nshort\n"), max_chars=100)

    assert [c.content for c in chunks] == ["x" * 100, "x" * 50 + "\n\nshort"]


def test_crlf_text_is_handled():
    chunks = chunk_document(doc("# Fees\r\n\r\n## S\r\n\r\nOne.\r\n\r\nTwo.\r\n"))

    assert [c.content for c in chunks] == ["One.\n\nTwo."]


def test_every_chunk_respects_the_default_cap():
    paragraphs = "\n\n".join(f"Paragraph {i} " + "text " * 40 for i in range(40))
    chunks = chunk_document(doc(f"# Fees\n\n## S\n\n{paragraphs}\n"))

    assert len(chunks) > 1
    assert all(len(c.content) <= 1200 for c in chunks)
    assert [c.chunk_index for c in chunks] == list(range(len(chunks)))


@pytest.mark.parametrize("max_chars", [99, 0, -1])
def test_max_chars_below_100_is_rejected(max_chars: int):
    with pytest.raises(ValueError):
        chunk_document(doc("# Fees\n\n## S\n\nText.\n"), max_chars=max_chars)


def test_max_chars_of_100_is_accepted():
    assert chunk_document(doc("# Fees\n\n## S\n\nText.\n"), max_chars=100)


def test_embedding_text_includes_title_and_section():
    chunk = Chunk("acme", "fees", 0, "Fees", "Service fee", "acme/fees.md", "Ten percent.")

    assert embedding_text(chunk) == "Fees - Service fee\n\nTen percent."


def test_embedding_text_without_section_uses_title_only():
    chunk = Chunk("acme", "fees", 0, "Fees", "", "acme/fees.md", "Intro.")

    assert embedding_text(chunk) == "Fees\n\nIntro."
