import json
from pathlib import Path

import pytest

from evals.calibrate import (
    CANDIDATES, choose_threshold, main, negative_similarity, positive_similarity, read_applied_thresholds,
)
from evals.cases import RetrievalCase
from evals.rag_client import RagError
from support import NEGATIVE_ROW, POSITIVE_ROW, TICKET_ROW, row, write_lines

TOKEN = "s" * 40
CASE = RetrievalCase(id="r-1", category="policy", tenant_id="acme", question="q", kind="answerable",
                     document_id="fees", section="Foreign-currency fee", must_mention=("2.5%",))


def hit(document_id: str, section: str, similarity) -> dict:
    return {"similarity": similarity, "citation": {"document_id": document_id, "section": section}}


# ---------- positive_similarity / negative_similarity ----------

def test_positive_takes_the_best_matching_chunk():
    results = [hit("fees", "Payout fees", 0.9), hit("fees", "Foreign-currency fee", 0.6),
               hit("fees", "Foreign-currency fee", 0.7)]
    assert positive_similarity(CASE, results) == 0.7


def test_positive_none_when_missing_or_bm25_only():
    assert positive_similarity(CASE, [hit("fees", "Payout fees", 0.9)]) is None
    assert positive_similarity(CASE, [hit("fees", "Foreign-currency fee", None), hit("fees", "Payout fees", 0.9)]) is None
    assert positive_similarity(CASE, [hit("payments-and-holds", "Foreign-currency fee", 0.8)]) is None
    assert positive_similarity(CASE, []) is None


def test_negative_takes_the_highest_similarity():
    assert negative_similarity([hit("a", "b", 0.2), hit("c", "d", None), hit("e", "f", 0.45)]) == 0.45
    assert negative_similarity([hit("a", "b", None)]) == 0.0
    assert negative_similarity([]) == 0.0


# ---------- choose_threshold ----------

def test_separable_data_picks_the_middle_of_the_gap():
    threshold = choose_threshold([0.7, 0.8, 0.75], [0.3, 0.4])
    # Every t in 0.41 ... 0.70 is perfect: 30 candidates, the middle one (index 15) is 0.56.
    assert threshold.min_similarity == 0.56
    assert 0.4 < threshold.min_similarity <= 0.7
    assert (threshold.accepted_positives, threshold.total_positives) == (3, 3)
    assert (threshold.rejected_negatives, threshold.total_negatives) == (2, 2)
    assert threshold.separable is True


def test_overlapping_data_maximizes_correct_decisions():
    positives = [0.6, 0.7, 0.8, 0.45]
    negatives = [0.3, 0.5, 0.35]
    threshold = choose_threshold(positives, negatives)
    best = max(
        sum(p >= t for p in positives) + sum(n < t for n in negatives) for t in CANDIDATES
    )
    assert threshold.accepted_positives + threshold.rejected_negatives == best == 6
    # 0.36 ... 0.45 (one negative accepted) and 0.51 ... 0.60 (one positive lost) both reach 6: 20 tied
    # candidates sorted ascending, index 10 is 0.51.
    assert threshold.min_similarity == 0.51
    assert threshold.separable is False


def test_none_positives_are_never_accepted():
    threshold = choose_threshold([None, 0.8], [0.2])
    assert threshold.accepted_positives == 1
    assert threshold.separable is False
    assert 0.2 < threshold.min_similarity <= 0.8


def test_ties_pick_the_middle_candidate():
    # Every t in 0.01 ... 0.50 is perfect: 50 candidates, index 25 is 0.26.
    assert choose_threshold([0.5], [0.0]).min_similarity == 0.26
    # A single perfect candidate.
    assert choose_threshold([0.51], [0.5]).min_similarity == 0.51


def test_negative_similarities_below_zero_are_allowed():
    assert choose_threshold([1.0], [-1.0]).separable is True


@pytest.mark.parametrize("positives, negatives", [
    ([], [0.2]), ([0.5], []), ([1.2], [0.1]), ([0.5], [-1.5]), ([float("nan")], [0.1]), ([0.5], [None]),
    ([True], [0.1]), (["0.5"], [0.1]),
])
def test_invalid_input_raises(positives, negatives):
    with pytest.raises(ValueError):
        choose_threshold(positives, negatives)


# ---------- CLI ----------

@pytest.fixture
def cases_dir(tmp_path: Path) -> Path:
    folder = tmp_path / "cases"
    write_lines(folder, "tickets.jsonl", [TICKET_ROW])  # ticket cases are ignored by calibration
    write_lines(folder, "policy_retrieval.jsonl", [POSITIVE_ROW, row(POSITIVE_ROW, id="r-2", tenant_id="globex")])
    write_lines(folder, "retrieval_unanswerable.jsonl", [NEGATIVE_ROW, row(NEGATIVE_ROW, id="n-2", tenant_id="acme")])
    return folder


class FakeSearch:
    def __init__(self, fail_on: str | None = None):
        self.calls = []
        self.fail_on = fail_on

    def __call__(self, base_url, token, tenant_id, query, top_k):
        self.calls.append((base_url, token, tenant_id, query, top_k))
        if self.fail_on is not None and tenant_id == self.fail_on:
            raise RagError("search failed: HTTP 503")
        if "foreign-currency" in query:
            return [hit("fees", "Foreign-currency fee", 0.72 if tenant_id == "acme" else 0.66), hit("fees", "x", 0.9)]
        return [hit("fees", "Payout fees", 0.31 if tenant_id == "globex" else 0.28)]


def env(**extra) -> dict:
    return {"RAG_SERVICE_TOKEN": TOKEN, **extra}


def test_cli_writes_the_report(cases_dir: Path, tmp_path: Path, capsys):
    out = tmp_path / "calibration" / "min_similarity.json"
    search = FakeSearch()

    code = main(["--top-k", "7", "--out", str(out)], env(), search=search, cases_dir=cases_dir)

    assert code == 0
    assert [(call[0], call[2], call[4]) for call in search.calls] == [
        ("http://127.0.0.1:8010", "acme", 7), ("http://127.0.0.1:8010", "globex", 7),
        ("http://127.0.0.1:8010", "globex", 7), ("http://127.0.0.1:8010", "acme", 7),
    ]
    report = json.loads(out.read_text(encoding="utf-8"))
    assert report["min_similarity"] == choose_threshold([0.72, 0.66], [0.31, 0.28]).min_similarity == 0.49
    assert report["separable"] is True
    assert (report["accepted_positives"], report["total_positives"]) == (2, 2)
    assert (report["rejected_negatives"], report["total_negatives"]) == (2, 2)
    assert report["top_k"] == 7
    assert report["cases"] == [
        {"id": "r-1", "kind": "answerable", "tenant_id": "acme", "similarity": 0.72},
        {"id": "r-2", "kind": "answerable", "tenant_id": "globex", "similarity": 0.66},
        {"id": "n-1", "kind": "unanswerable", "tenant_id": "globex", "similarity": 0.31},
        {"id": "n-2", "kind": "unanswerable", "tenant_id": "acme", "similarity": 0.28},
    ]
    captured = capsys.readouterr()
    assert "min_similarity 0.49" in captured.out
    for text in (captured.out, captured.err, out.read_text(encoding="utf-8")):
        assert TOKEN not in text


def test_cli_reads_the_url_from_the_environment(cases_dir: Path, tmp_path: Path):
    search = FakeSearch()
    assert main(["--dry-run"], env(EVALS_RAG_URL="https://rag.example.com"), search=search, cases_dir=cases_dir) == 0
    assert {call[0] for call in search.calls} == {"https://rag.example.com"}
    assert {call[1] for call in search.calls} == {TOKEN}


def test_cli_dry_run_writes_nothing(cases_dir: Path, tmp_path: Path, capsys):
    out = tmp_path / "report.json"
    assert main(["--dry-run", "--out", str(out)], env(), search=FakeSearch(), cases_dir=cases_dir) == 0
    assert not out.exists()
    assert "dry run" in capsys.readouterr().out


@pytest.mark.parametrize("environment", [{}, {"RAG_SERVICE_TOKEN": "   "}, {"RAG_SERVICE_TOKEN": "short-token"}])
def test_cli_exit_2_without_a_usable_token(cases_dir: Path, tmp_path: Path, capsys, environment):
    search = FakeSearch()
    assert main(["--out", str(tmp_path / "r.json")], environment, search=search, cases_dir=cases_dir) == 2
    assert search.calls == []
    assert "RAG_SERVICE_TOKEN" in capsys.readouterr().err
    assert "short-token" not in capsys.readouterr().err


@pytest.mark.parametrize("url", ["http://rag.example.com", "ftp://127.0.0.1", "nonsense"])
def test_cli_exit_2_on_an_invalid_url(cases_dir: Path, tmp_path: Path, url):
    search = FakeSearch()
    assert main(["--out", str(tmp_path / "r.json")], env(EVALS_RAG_URL=url), search=search, cases_dir=cases_dir) == 2
    assert search.calls == []


def test_cli_exit_2_on_invalid_case_files(tmp_path: Path):
    folder = tmp_path / "cases"
    write_lines(folder, "retrieval_unanswerable.jsonl", [row(NEGATIVE_ROW, expect={})])
    search = FakeSearch()
    assert main(["--out", str(tmp_path / "r.json")], env(), search=search, cases_dir=folder) == 2
    assert search.calls == []


@pytest.mark.parametrize("top_k", ["0", "21", "five"])
def test_cli_exit_2_on_invalid_top_k(cases_dir: Path, top_k):
    assert main(["--top-k", top_k], env(), search=FakeSearch(), cases_dir=cases_dir) == 2


def test_cli_exit_1_and_writes_nothing_when_a_search_fails(cases_dir: Path, tmp_path: Path, capsys):
    out = tmp_path / "report.json"
    code = main(["--out", str(out)], env(), search=FakeSearch(fail_on="globex"), cases_dir=cases_dir)

    assert code == 1
    assert not out.exists()
    captured = capsys.readouterr()
    assert "case r-2" in captured.err and "HTTP 503" in captured.err
    assert TOKEN not in captured.out + captured.err


def test_cli_redacts_the_token_even_if_an_error_echoes_it(cases_dir: Path, tmp_path: Path, capsys):
    def leaky(base_url, token, tenant_id, query, top_k):
        raise RagError(f"search failed for {token}")

    assert main(["--out", str(tmp_path / "r.json")], env(), search=leaky, cases_dir=cases_dir) == 1
    captured = capsys.readouterr()
    assert TOKEN not in captured.out + captured.err


def test_read_applied_thresholds(tmp_path: Path):
    settings = tmp_path / "appsettings.json"
    settings.write_text('{"Retrieval": {"TopK": 5, "MinSimilarity": 0.42}}', encoding="utf-8")
    options = tmp_path / "RetrievalOptions.cs"
    options.write_text("public const double DefaultMinSimilarity = 0.42;\n", encoding="utf-8")
    assert read_applied_thresholds(settings, options) == (0.42, 0.42)

    options.write_text("public const double Other = 1;\n", encoding="utf-8")
    with pytest.raises(ValueError):
        read_applied_thresholds(settings, options)
