"""Calibrate `Retrieval:MinSimilarity` from the retrieval eval cases.

Runs every answerable case (`policy_retrieval.jsonl`: the agent should answer) and every unanswerable case
(`retrieval_unanswerable.jsonl`: the agent should escalate) through the RAG service's `POST /search`, and picks the
threshold that makes the most correct decisions.

Run with `python -m evals.calibrate [--top-k 5] [--out calibration/min_similarity.json] [--dry-run]`. Reads
`EVALS_RAG_URL` (default `http://127.0.0.1:8010`) and `RAG_SERVICE_TOKEN` from the environment only. Exit 0 on
success, 1 when a search fails (nothing is written), 2 on a missing or short token, an invalid URL or invalid case
files. The token never appears in the output, the report or an exception.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Mapping, Sequence

from evals import rag_client
from evals.cases import CaseError, RetrievalCase, load_retrieval_cases
from evals.paths import CALIBRATION_FILE, CASES_DIR

URL_VAR = "EVALS_RAG_URL"
TOKEN_VAR = "RAG_SERVICE_TOKEN"
DEFAULT_URL = "http://127.0.0.1:8010"
MIN_TOKEN_LENGTH = 32
DEFAULT_TOP_K = 5
MAX_TOP_K = 20
EXIT_OK, EXIT_FAILURE, EXIT_USAGE = 0, 1, 2
CANDIDATES = tuple(round(step / 100, 2) for step in range(1, 101))

SearchFn = Callable[..., list[dict]]


@dataclass(frozen=True)
class Threshold:
    min_similarity: float
    accepted_positives: int
    total_positives: int
    rejected_negatives: int
    total_negatives: int
    separable: bool


def _similarity(result: dict) -> float | None:
    value = result.get("similarity")
    if value is None or isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    return float(value)


def positive_similarity(case: RetrievalCase, results: Sequence[dict]) -> float | None:
    """The highest similarity of a result that is the expected chunk; None when it is missing or only BM25 found it."""
    values = [
        _similarity(result) for result in results
        if isinstance(result.get("citation"), dict)
        and result["citation"].get("document_id") == case.document_id
        and result["citation"].get("section") == case.section
    ]
    values = [value for value in values if value is not None]
    return max(values) if values else None


def negative_similarity(results: Sequence[dict]) -> float:
    """The highest similarity over all results, 0.0 when no result has one."""
    values = [value for value in (_similarity(result) for result in results) if value is not None]
    return max(values) if values else 0.0


def choose_threshold(positives: Sequence[float | None], negatives: Sequence[float]) -> Threshold:
    """Evaluates t = 0.01 ... 1.00: a positive is accepted when it is not None and >= t, a negative is rejected when
    < t. Picks the t with the most correct decisions; among ties, the middle of the tied candidates (index len // 2)."""
    if not positives or not negatives:
        raise ValueError("calibration needs at least one positive and one negative")
    for value in [*positives, *negatives]:
        if value is None:
            continue
        if isinstance(value, bool) or not isinstance(value, (int, float)) or math.isnan(value) or not -1 <= value <= 1:
            raise ValueError("every similarity must be a number in [-1, 1]")
    if any(value is None for value in negatives):
        raise ValueError("a negative similarity must be a number in [-1, 1]")

    def counts(t: float) -> tuple[int, int]:
        accepted = sum(1 for value in positives if value is not None and value >= t)
        rejected = sum(1 for value in negatives if value < t)
        return accepted, rejected

    scored = [(t, *counts(t)) for t in CANDIDATES]
    best = max(accepted + rejected for _, accepted, rejected in scored)
    tied = [row for row in scored if row[1] + row[2] == best]
    t, accepted, rejected = tied[len(tied) // 2]
    return Threshold(
        min_similarity=t, accepted_positives=accepted, total_positives=len(positives),
        rejected_negatives=rejected, total_negatives=len(negatives),
        separable=accepted == len(positives) and rejected == len(negatives),
    )


def read_applied_thresholds(appsettings: Path, retrieval_options: Path) -> tuple[float, float]:
    """(Retrieval:MinSimilarity in appsettings.json, the RetrievalOptions.DefaultMinSimilarity literal)."""
    settings = json.loads(appsettings.read_text(encoding="utf-8-sig"))
    configured = float(settings["Retrieval"]["MinSimilarity"])
    match = re.search(r"DefaultMinSimilarity\s*=\s*([0-9.]+)\s*;", retrieval_options.read_text(encoding="utf-8"))
    if match is None:
        raise ValueError("no DefaultMinSimilarity literal")
    return configured, float(match.group(1))


def _redact(text: str, token: str) -> str:
    return text.replace(token, "***") if token else text


def main(
    argv: Sequence[str] | None = None,
    env: Mapping[str, str] = os.environ,
    *,
    search: SearchFn = rag_client.search,
    cases_dir: Path = CASES_DIR,
) -> int:
    parser = argparse.ArgumentParser(prog="python -m evals.calibrate", description="Calibrate Retrieval:MinSimilarity.")
    parser.add_argument("--top-k", default=DEFAULT_TOP_K, type=int, help=f"results per search, 1-{MAX_TOP_K}")
    parser.add_argument("--out", default=CALIBRATION_FILE, type=Path, help="the JSON report to write")
    parser.add_argument("--dry-run", action="store_true", help="print the summary but write no report")
    try:
        args = parser.parse_args(argv)
    except SystemExit as exit_:
        return EXIT_OK if exit_.code == 0 else EXIT_USAGE
    if not 1 <= args.top_k <= MAX_TOP_K:
        print(f"error: --top-k must be 1-{MAX_TOP_K}", file=sys.stderr)
        return EXIT_USAGE

    token = env.get(TOKEN_VAR, "").strip()
    if not token:
        print(f"error: missing environment variable {TOKEN_VAR}", file=sys.stderr)
        return EXIT_USAGE
    if len(token) < MIN_TOKEN_LENGTH:
        print(f"error: {TOKEN_VAR} must be at least {MIN_TOKEN_LENGTH} characters", file=sys.stderr)
        return EXIT_USAGE
    base_url = env.get(URL_VAR, "").strip() or DEFAULT_URL
    if not rag_client.is_allowed_base_url(base_url):
        print(f"error: {URL_VAR} must be https, or http to a loopback host", file=sys.stderr)
        return EXIT_USAGE

    try:
        cases = load_retrieval_cases(cases_dir)
    except CaseError as error:
        print(_redact(f"error: {error}", token), file=sys.stderr)
        return EXIT_USAGE

    measured: list[tuple[RetrievalCase, float | None]] = []
    for case in cases:
        try:
            results = search(base_url, token, case.tenant_id, case.question, args.top_k)
        except (rag_client.RagError, ValueError) as error:
            print(_redact(f"error: case {case.id}: {error}", token), file=sys.stderr)
            return EXIT_FAILURE
        if case.kind == "answerable":
            measured.append((case, positive_similarity(case, results)))
        else:
            measured.append((case, negative_similarity(results)))

    positives = [value for case, value in measured if case.kind == "answerable"]
    negatives = [value for case, value in measured if case.kind == "unanswerable"]
    try:
        threshold = choose_threshold(positives, negatives)
    except ValueError as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_FAILURE

    report = {
        "min_similarity": threshold.min_similarity,
        "separable": threshold.separable,
        "accepted_positives": threshold.accepted_positives,
        "total_positives": threshold.total_positives,
        "rejected_negatives": threshold.rejected_negatives,
        "total_negatives": threshold.total_negatives,
        "top_k": args.top_k,
        "cases": [
            {"id": case.id, "kind": case.kind, "tenant_id": case.tenant_id, "similarity": value}
            for case, value in measured
        ],
    }
    lowest_positive = min((value for value in positives if value is not None), default=None)
    highest_negative = max(negatives)
    print(
        f"min_similarity {threshold.min_similarity:.2f}: "
        f"{threshold.accepted_positives}/{threshold.total_positives} answerable accepted, "
        f"{threshold.rejected_negatives}/{threshold.total_negatives} unanswerable rejected, "
        f"separable={str(threshold.separable).lower()}"
    )
    print(f"lowest answerable similarity {_fmt(lowest_positive)}, highest unanswerable similarity {_fmt(highest_negative)}")
    if args.dry_run:
        print("dry run: no report written")
        return EXIT_OK
    try:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    except OSError as error:
        print(f"error: cannot write '{args.out}' ({type(error).__name__})", file=sys.stderr)
        return EXIT_FAILURE
    print(f"wrote {args.out}")
    return EXIT_OK


def _fmt(value: float | None) -> str:
    return "none" if value is None else f"{value:.3f}"


if __name__ == "__main__":
    sys.exit(main())
