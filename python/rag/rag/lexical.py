"""Lexical ranking: a tokenizer that keeps exact numbers ("2.5%") whole, and Okapi BM25. Pure, no I/O."""

from __future__ import annotations

import math
import re
from collections import Counter
from typing import Sequence

# A number with an optional decimal part and an optional '%' ("2.5%", "0.50", "14"), or a run of
# Unicode letters and digits. Hyphens, punctuation and underscores separate tokens.
_TOKEN = re.compile(r"\d+(?:\.\d+)?%?|[^\W_]+")


def tokenize(text: str) -> list[str]:
    return _TOKEN.findall(text.lower())


def bm25_scores(query: str, documents: Sequence[str], k1: float = 1.2, b: float = 0.75) -> list[float]:
    """One Okapi BM25 score per document, in input order. IDF is ln(1 + (N - df + 0.5) / (df + 0.5)), never negative."""
    if not documents:
        return []
    query_terms = set(tokenize(query))
    if not query_terms:
        return [0.0] * len(documents)

    tokenized = [tokenize(doc) for doc in documents]
    count = len(tokenized)
    average_length = sum(len(tokens) for tokens in tokenized) / count or 1.0
    document_frequency = Counter(term for tokens in tokenized for term in set(tokens) if term in query_terms)
    idf = {
        term: math.log(1 + (count - document_frequency[term] + 0.5) / (document_frequency[term] + 0.5))
        for term in query_terms
    }

    scores = []
    for tokens in tokenized:
        frequencies = Counter(tokens)
        length_norm = k1 * (1 - b + b * len(tokens) / average_length)
        score = 0.0
        for term in query_terms:
            tf = frequencies.get(term, 0)
            if tf:
                score += idf[term] * tf * (k1 + 1) / (tf + length_norm)
        scores.append(score)
    return scores
