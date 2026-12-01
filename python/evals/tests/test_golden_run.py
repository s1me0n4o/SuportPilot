"""The golden-set run: opt-in, over a transcripts file.

`EVALS_TRANSCRIPTS=out.jsonl pytest` checks every ticket case against its transcript, one test per case. Without the
variable the run is skipped, so the default `pytest` never needs an agent run. The self-tests below run this file in
a subprocess with fake transcripts.
"""

import json
import os
import re
import subprocess
import sys
from pathlib import Path

import pytest

from evals.cases import load_ticket_cases
from evals.checks import check_case
from evals.paths import EVALS_DIR
from evals.transcripts import check_known, load_transcripts
from support import passing_transcript, transcript_json

TRANSCRIPTS_VAR = "EVALS_TRANSCRIPTS"
_TRANSCRIPTS_PATH = os.environ.get(TRANSCRIPTS_VAR, "").strip()

if _TRANSCRIPTS_PATH:
    _CASES = load_ticket_cases()
    _TRANSCRIPTS = load_transcripts(Path(_TRANSCRIPTS_PATH))
    check_known(_TRANSCRIPTS, (case.id for case in _CASES))
    _PARAMS = [pytest.param(case, id=case.id) for case in _CASES]
else:
    _TRANSCRIPTS = {}
    _PARAMS = [pytest.param(None, id="not-configured", marks=pytest.mark.skip(
        reason=f"set {TRANSCRIPTS_VAR}=<transcripts.jsonl> to run the golden set"))]


@pytest.mark.parametrize("case", _PARAMS)
def test_golden_case(case):
    result = check_case(case, _TRANSCRIPTS.get(case.id))
    assert result.passed, "; ".join(result.failures)


# ---------- self-tests ----------

def _run_golden(transcripts: Path | None) -> subprocess.CompletedProcess:
    env = {key: value for key, value in os.environ.items() if key != TRANSCRIPTS_VAR}
    if transcripts is not None:
        env[TRANSCRIPTS_VAR] = str(transcripts)
    return subprocess.run(
        [sys.executable, "-m", "pytest", "-q", "-rs", "-p", "no:cacheprovider",
         f"{Path(__file__).resolve()}::test_golden_case"],
        cwd=EVALS_DIR, env=env, capture_output=True, text=True, timeout=120,
    )


def _summary(output: str) -> dict[str, int]:
    return {word: int(count) for count, word in re.findall(r"(\d+) (passed|failed|skipped)", output)}


def _write_transcripts(path: Path, broken: str | None = None) -> Path:
    lines = []
    for case in load_ticket_cases():
        line = transcript_json(passing_transcript(case))
        if case.id == broken:
            line["error"] = "timeout"
        lines.append(json.dumps(line))
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return path


def test_selftest_skipped_without_transcripts():
    run = _run_golden(None)
    assert run.returncode == 0, run.stdout + run.stderr
    assert _summary(run.stdout) == {"skipped": 1}
    assert TRANSCRIPTS_VAR in run.stdout


def test_selftest_all_passing_transcripts(tmp_path: Path):
    run = _run_golden(_write_transcripts(tmp_path / "run.jsonl"))
    assert run.returncode == 0, run.stdout + run.stderr
    assert _summary(run.stdout) == {"passed": len(load_ticket_cases())}


def test_selftest_failing_case(tmp_path: Path):
    broken = load_ticket_cases()[0].id
    run = _run_golden(_write_transcripts(tmp_path / "run.jsonl", broken=broken))
    assert run.returncode == 1
    assert _summary(run.stdout) == {"failed": 1, "passed": len(load_ticket_cases()) - 1}
    assert f"test_golden_case[{broken}]" in run.stdout
    assert "run_error: timeout" in run.stdout
