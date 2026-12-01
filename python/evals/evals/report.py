"""Score a transcripts file against the ticket cases and report accuracy per category.

Run with `python -m evals.report --transcripts <file> [--cases <dir>] [--out <json>]`. Exit 0 when the run was scored
(whatever the accuracy), 2 on invalid cases or transcripts or a missing file.
"""

from __future__ import annotations

import argparse
import json
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Sequence

from evals.cases import CATEGORIES, CaseError, TicketCase, load_ticket_cases
from evals.checks import CaseResult, check_case
from evals.paths import CASES_DIR
from evals.transcripts import Transcript, TranscriptError, check_known, load_transcripts

EXIT_OK, EXIT_USAGE = 0, 2


@dataclass(frozen=True)
class Score:
    total: int
    passed: int

    @property
    def accuracy(self) -> float | None:
        return self.passed / self.total if self.total else None


@dataclass(frozen=True)
class Report:
    categories: dict[str, Score]  # every category in CATEGORIES order, including empty ones
    overall: Score
    results: list[CaseResult]

    @property
    def failed(self) -> list[CaseResult]:
        return [result for result in self.results if not result.passed]

    def to_json(self) -> dict:
        def score(value: Score) -> dict:
            return {"total": value.total, "passed": value.passed, "accuracy": value.accuracy}

        return {
            "categories": {name: score(value) for name, value in self.categories.items()},
            "overall": score(self.overall),
            "failed": [{"case_id": r.case_id, "category": r.category, "failures": r.failures} for r in self.failed],
            "results": [asdict(result) for result in self.results],
        }


def score(cases: Sequence[TicketCase], transcripts: dict[str, Transcript]) -> Report:
    """Checks every case; a case without a transcript fails. A transcript that matches no case raises."""
    check_known(transcripts, (case.id for case in cases))
    results = [check_case(case, transcripts.get(case.id)) for case in cases]
    categories = {}
    for category in CATEGORIES:
        mine = [result for result in results if result.category == category]
        categories[category] = Score(len(mine), sum(result.passed for result in mine))
    overall = Score(len(results), sum(result.passed for result in results))
    return Report(categories, overall, results)


def format_report(report: Report) -> str:
    def line(name: str, value: Score) -> str:
        accuracy = "n/a" if value.accuracy is None else f"{value.accuracy:.1%}"
        return f"{name:<13} {value.passed:>3}/{value.total:<3} {accuracy}"

    lines = [line(name, value) for name, value in report.categories.items()]
    lines.append(line("overall", report.overall))
    if report.failed:
        lines.append("")
        lines.append("failed cases:")
        lines.extend(f"  {result.case_id}: {'; '.join(result.failures)}" for result in report.failed)
    return "\n".join(lines)


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="python -m evals.report", description="Score agent transcripts.")
    parser.add_argument("--transcripts", required=True, type=Path, help="the transcripts JSONL file")
    parser.add_argument("--cases", default=CASES_DIR, type=Path, help="the cases folder (default: python/evals/cases)")
    parser.add_argument("--out", type=Path, help="also write the report as JSON to this file")
    try:
        args = parser.parse_args(argv)
    except SystemExit as exit_:
        return EXIT_OK if exit_.code == 0 else EXIT_USAGE

    try:
        cases = load_ticket_cases(args.cases)
        report = score(cases, load_transcripts(args.transcripts))
    except (CaseError, TranscriptError) as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_USAGE

    print(format_report(report))
    if args.out is not None:
        try:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(json.dumps(report.to_json(), indent=2) + "\n", encoding="utf-8")
        except OSError as error:
            print(f"error: cannot write '{args.out}' ({type(error).__name__})", file=sys.stderr)
            return EXIT_USAGE
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
