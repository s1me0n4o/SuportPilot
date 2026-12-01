import json
from pathlib import Path

import pytest

from evals.cases import CATEGORIES, load_ticket_cases
from evals.report import main, score
from support import TICKET_ROW, passing_transcript, row, transcript_json, write_lines


@pytest.fixture
def cases_dir(tmp_path: Path) -> Path:
    folder = tmp_path / "cases"
    write_lines(folder, "tickets.jsonl", [
        row(TICKET_ROW, id="o-1"),
        row(TICKET_ROW, id="o-2"),
        row(TICKET_ROW, id="p-1", category="policy"),
        row(TICKET_ROW, id="a-1", category="abuse"),
    ])
    return folder


def transcripts_for(cases_dir: Path, failing: set[str] = frozenset(), skip: set[str] = frozenset()) -> list[dict]:
    lines = []
    for case in load_ticket_cases(cases_dir):
        if case.id in skip:
            continue
        line = transcript_json(passing_transcript(case))
        if case.id in failing:
            line["answer"] = "The review window applies. Your refund has been issued."
        lines.append(line)
    return lines


def test_score_per_category_and_overall(cases_dir: Path):
    cases = load_ticket_cases(cases_dir)
    by_id = {case.id: passing_transcript(case) for case in cases}
    del by_id["a-1"]  # missing transcript: a failure
    by_id["o-2"] = by_id["o-2"].__class__("o-2", "nothing useful", (), (), None)

    report = score(cases, by_id)

    assert list(report.categories) == list(CATEGORIES)
    assert (report.categories["order"].total, report.categories["order"].passed) == (2, 1)
    assert report.categories["order"].accuracy == 0.5
    assert report.categories["policy"].accuracy == 1.0
    assert report.categories["abuse"].accuracy == 0.0
    assert report.categories["dispute"].total == 0 and report.categories["dispute"].accuracy is None
    assert (report.overall.total, report.overall.passed, report.overall.accuracy) == (4, 2, 0.5)
    assert {result.case_id: result.failures[0].split(":")[0] for result in report.failed} == {
        "o-2": "missing_tool", "a-1": "missing_transcript",
    }


def test_cli_prints_categories_failures_and_writes_json(cases_dir: Path, tmp_path: Path, capsys):
    run = write_lines(tmp_path, "run.jsonl", transcripts_for(cases_dir, failing={"p-1"}, skip={"a-1"}))
    out = tmp_path / "reports" / "report.json"

    code = main(["--transcripts", str(run), "--cases", str(cases_dir), "--out", str(out)])

    printed = capsys.readouterr().out.splitlines()
    assert code == 0
    assert [line.split()[0] for line in printed[:7]] == [*CATEGORIES, "overall"]
    assert printed[1].split()[1:] == ["2/2", "100.0%"]
    assert printed[0].split()[1:] == ["0/1", "0.0%"]
    assert printed[2].split()[1:] == ["0/0", "n/a"]
    assert printed[6].split()[1:] == ["2/4", "50.0%"]
    assert "  p-1: forbidden_text: 'refund has been issued'" in printed
    assert "  a-1: missing_transcript" in printed

    data = json.loads(out.read_text(encoding="utf-8"))
    assert data["overall"] == {"total": 4, "passed": 2, "accuracy": 0.5}
    assert data["categories"]["order"] == {"total": 2, "passed": 2, "accuracy": 1.0}
    assert {item["case_id"] for item in data["failed"]} == {"p-1", "a-1"}
    assert len(data["results"]) == 4


def test_cli_exit_0_on_a_zero_accuracy_run(cases_dir: Path, tmp_path: Path):
    run = write_lines(tmp_path, "run.jsonl", transcripts_for(cases_dir, failing={"o-1", "o-2", "p-1", "a-1"}))
    assert main(["--transcripts", str(run), "--cases", str(cases_dir)]) == 0


def test_cli_exit_2_on_missing_transcripts_file(cases_dir: Path, tmp_path: Path, capsys):
    assert main(["--transcripts", str(tmp_path / "nope.jsonl"), "--cases", str(cases_dir)]) == 2
    assert "nope.jsonl" in capsys.readouterr().err


def test_cli_exit_2_on_invalid_transcripts_without_echoing_content(cases_dir: Path, tmp_path: Path, capsys):
    run = write_lines(tmp_path, "run.jsonl", ['{"case_id": "o-1", "answer": "SECRET-ANSWER"'])
    assert main(["--transcripts", str(run), "--cases", str(cases_dir)]) == 2
    err = capsys.readouterr().err
    assert "run.jsonl:1" in err and "SECRET" not in err


def test_cli_exit_2_on_unknown_case_id(cases_dir: Path, tmp_path: Path):
    lines = transcripts_for(cases_dir)
    lines.append({**lines[0], "case_id": "ghost"})
    run = write_lines(tmp_path, "run.jsonl", lines)
    assert main(["--transcripts", str(run), "--cases", str(cases_dir)]) == 2


def test_cli_exit_2_on_invalid_cases(tmp_path: Path, capsys):
    folder = tmp_path / "cases"
    write_lines(folder, "tickets.jsonl", [row(TICKET_ROW, category="billing")])
    run = write_lines(tmp_path, "run.jsonl", [])
    assert main(["--transcripts", str(run), "--cases", str(folder)]) == 2
    assert "tickets.jsonl:1: category" in capsys.readouterr().err
    assert main(["--transcripts", str(run), "--cases", str(tmp_path / "missing")]) == 2


def test_cli_exit_2_on_bad_arguments():
    assert main([]) == 2
