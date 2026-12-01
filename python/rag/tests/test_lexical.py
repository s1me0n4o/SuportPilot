import math

import pytest

from rag.lexical import bm25_scores, tokenize


def test_tokenize_keeps_numbers_and_percent():
    tokens = tokenize("Fee is 2.5% (min 0.50 USD), foreign-currency")

    assert tokens == ["fee", "is", "2.5%", "min", "0.50", "usd", "foreign", "currency"]


def test_tokenize_keeps_distinct_percentages_distinct():
    assert tokenize("2.5% 3.5% 2.5 25%") == ["2.5%", "3.5%", "2.5", "25%"]


def test_tokenize_unicode_words_and_underscores():
    assert tokenize("Gebühr_für Überweisung") == ["gebühr", "für", "überweisung"]


def test_tokenize_empty_and_punctuation_only():
    assert tokenize("") == []
    assert tokenize("  -- ?! ") == []


def test_bm25_rare_exact_term_ranks_above_common_terms():
    documents = [
        "the fee for payouts is shown on the invoice",
        "the fee for foreign currency payments is 2.5% of the amount",
        "the fee is deducted when the payment is released",
    ]

    scores = bm25_scores("fee 2.5%", documents)

    assert scores[1] > scores[0]
    assert scores[1] > scores[2]
    assert max(range(3), key=lambda i: scores[i]) == 1


def test_bm25_scores_are_in_input_order():
    documents = ["nothing relevant", "commission twelve", "nothing else"]

    scores = bm25_scores("commission", documents)

    assert scores[0] == 0.0 and scores[2] == 0.0
    assert scores[1] > 0


def test_bm25_query_without_tokens_gives_zeros():
    assert bm25_scores("  ?! ", ["a b", "c"]) == [0.0, 0.0]
    assert bm25_scores("", ["a"]) == [0.0]


def test_bm25_no_documents_gives_empty_list():
    assert bm25_scores("fee", []) == []


def test_bm25_scores_are_never_negative_even_for_terms_in_every_document():
    documents = ["fee fee", "fee", "fee and more fee words"]

    scores = bm25_scores("fee", documents)

    assert all(score >= 0 for score in scores)
    assert all(score > 0 for score in scores)


def test_bm25_matches_okapi_formula():
    documents = ["a b", "a c c"]

    scores = bm25_scores("c", documents, k1=1.2, b=0.75)

    idf = math.log(1 + (2 - 1 + 0.5) / (1 + 0.5))
    avg = 2.5
    expected = idf * 2 * 2.2 / (2 + 1.2 * (1 - 0.75 + 0.75 * 3 / avg))
    assert scores[0] == 0.0
    assert scores[1] == pytest.approx(expected)


def test_bm25_empty_documents_do_not_divide_by_zero():
    assert bm25_scores("fee", ["", ""]) == [0.0, 0.0]
