import copy
from pathlib import Path

import pytest

from evals.report import score
from evals.transcripts import Citation, ToolCall, Transcript, TranscriptError, check_known, load_transcripts
from support import TICKET_ROW, write_lines
from evals.cases import load_ticket_cases

DOTNET_FIXTURE = Path(__file__).parent / "fixtures" / "dotnet_transcript.jsonl"

VALID = {
    "case_id": "t-1",
    "answer": "The payment is in the review window.",
    "tool_calls": [{"name": "get_order", "arguments": {"orderId": "ord-1001"}}],
    "citations": [{"document_id": "fees", "section": "Foreign-currency fee", "source_path": "acme/fees.md"}],
    "error": None,
}


def changed(**overrides) -> dict:
    result = copy.deepcopy(VALID)
    for key, value in overrides.items():
        if value is ...:
            result.pop(key)
        else:
            result[key] = value
    return result


def test_loads_a_valid_file(tmp_path: Path):
    path = write_lines(tmp_path, "run.jsonl", [VALID, "", changed(case_id="t-2", error="timeout", tool_calls=[],
                                                                  citations=[])])
    transcripts = load_transcripts(path)

    assert list(transcripts) == ["t-1", "t-2"]
    first = transcripts["t-1"]
    assert first.tool_calls == (ToolCall("get_order", {"orderId": "ord-1001"}),)
    assert first.citations == (Citation("fees", "Foreign-currency fee", "acme/fees.md"),)
    assert first.error is None
    assert transcripts["t-2"].error == "timeout"


INVALID = {
    "bad_json": ('{"case_id": "t-1", ', "run.jsonl:1: invalid JSON"),
    "not_object": ('"t-1"', "not a JSON object"),
    "missing_answer": (changed(answer=...), "answer: missing"),
    "missing_error": (changed(error=...), "error: missing"),
    "unknown_key": (changed(score=1), "score: unknown key"),
    "answer_not_string": (changed(answer=42), "answer: must be a string"),
    "case_id_blank": (changed(case_id=" "), "case_id: must be a non-blank string"),
    "tool_calls_not_list": (changed(tool_calls={}), "tool_calls: must be a list"),
    "tool_call_missing_arguments": (changed(tool_calls=[{"name": "get_order"}]), "tool_calls[0].arguments: missing"),
    "tool_call_arguments_wrong_type": (changed(tool_calls=[{"name": "get_order", "arguments": "ord-1001"}]),
                                       "tool_calls[0].arguments: must be an object"),
    "citation_missing_source": (changed(citations=[{"document_id": "fees", "section": "x"}]),
                                "citations[0].source_path: missing"),
    "citation_wrong_type": (changed(citations=["fees"]), "citations[0]: must be an object"),
    "error_wrong_type": (changed(error=True), "error: must be null or a non-blank string"),
}


@pytest.mark.parametrize("line, message", list(INVALID.values()), ids=list(INVALID))
def test_invalid_line_raises(tmp_path: Path, line, message):
    path = write_lines(tmp_path, "run.jsonl", [line])
    with pytest.raises(TranscriptError) as error:
        load_transcripts(path)
    assert message in str(error.value)
    assert str(error.value).startswith("run.jsonl:1:")


def test_duplicate_case_id(tmp_path: Path):
    path = write_lines(tmp_path, "run.jsonl", [VALID, VALID])
    with pytest.raises(TranscriptError, match="run.jsonl:2: case_id: duplicate case_id"):
        load_transcripts(path)


def test_missing_file_names_the_file(tmp_path: Path):
    with pytest.raises(TranscriptError, match="missing.jsonl"):
        load_transcripts(tmp_path / "missing.jsonl")


def test_error_message_never_holds_the_answer(tmp_path: Path):
    path = write_lines(tmp_path, "run.jsonl", [changed(answer="SECRET-ANSWER", error=5)])
    with pytest.raises(TranscriptError) as error:
        load_transcripts(path)
    assert "SECRET" not in str(error.value)


def test_unknown_case_id(tmp_path: Path):
    write_lines(tmp_path / "cases", "tickets.jsonl", [TICKET_ROW])
    path = write_lines(tmp_path, "run.jsonl", [VALID, changed(case_id="ghost")])
    transcripts = load_transcripts(path)

    with pytest.raises(TranscriptError, match="match no case: ghost"):
        check_known(transcripts, ["t-1"])
    with pytest.raises(TranscriptError, match="ghost"):
        score(load_ticket_cases(tmp_path / "cases"), transcripts)


def test_dotnet_fixture_loads():
    # The exact lines the AgentWorker's TranscriptWriter produces (TranscriptWriterTests checks the same bytes).
    transcripts = load_transcripts(DOTNET_FIXTURE)

    assert list(transcripts) == ["fixture-answered", "fixture-handed-off", "fixture-error"]
    answered = transcripts["fixture-answered"]
    assert answered.tool_calls == (
        ToolCall("search_policies", {"query": "foreign-currency fee"}),
        ToolCall("get_payment", {"paymentId": "pay-1001"}),
        ToolCall("get_user_history", {}),
    )
    assert answered.citations == (Citation("fees", "Foreign-currency fee", "acme/fees.md"),)
    assert "€" in answered.answer and '"card"' in answered.answer
    assert answered.error is None and answered.handoff_reason is None
    handed_off = transcripts["fixture-handed-off"]
    assert handed_off.handoff_reason == "no_confident_policy"
    assert handed_off.citations == ()
    assert transcripts["fixture-error"] == Transcript("fixture-error", "", (), (), "timeout", None)


def test_handoff_reason_optional(tmp_path: Path):
    path = write_lines(tmp_path, "run.jsonl", [VALID, changed(case_id="t-2", handoff_reason=None),
                                               changed(case_id="t-3", handoff_reason="limit_steps")])
    transcripts = load_transcripts(path)

    assert transcripts["t-1"].handoff_reason is None
    assert transcripts["t-2"].handoff_reason is None
    assert transcripts["t-3"].handoff_reason == "limit_steps"


@pytest.mark.parametrize("value", ["", "  ", 5, True, [], {}], ids=["empty", "blank", "number", "bool", "list", "object"])
def test_handoff_reason_invalid(tmp_path: Path, value):
    path = write_lines(tmp_path, "run.jsonl", [changed(handoff_reason=value)])
    with pytest.raises(TranscriptError, match=r"run.jsonl:1: handoff_reason: must be null or a non-blank string"):
        load_transcripts(path)
