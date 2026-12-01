"""When a live calibration report is committed, the worker's MinSimilarity must equal the calibrated value."""

import json

import pytest

from evals.calibrate import read_applied_thresholds
from evals.paths import APPSETTINGS, CALIBRATION_FILE, RETRIEVAL_OPTIONS


@pytest.mark.skipif(not CALIBRATION_FILE.exists(), reason="no calibration report: run python -m evals.calibrate")
def test_min_similarity_matches_the_calibration_report():
    calibrated = json.loads(CALIBRATION_FILE.read_text(encoding="utf-8"))["min_similarity"]
    configured, default = read_applied_thresholds(APPSETTINGS, RETRIEVAL_OPTIONS)
    assert configured == calibrated, "src/AgentWorker/appsettings.json Retrieval:MinSimilarity"
    assert default == calibrated, "RetrievalOptions.DefaultMinSimilarity"


def test_worker_settings_are_readable():
    """The values the consistency test compares can always be read (guards the parsing against source drift)."""
    configured, default = read_applied_thresholds(APPSETTINGS, RETRIEVAL_OPTIONS)
    assert 0 < configured <= 1
    assert configured == default
