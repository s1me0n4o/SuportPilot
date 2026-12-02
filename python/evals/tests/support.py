"""Shared test helpers: case rows, temp case folders and fake transcripts."""

from __future__ import annotations

import copy
import json
from pathlib import Path

from evals.cases import TicketCase
from evals.checks import HAND_OFF_ANSWER
from evals.transcripts import Citation, ToolCall, Transcript

TICKET_ROW = {
    "id": "t-1",
    "category": "order",
    "tenant_id": "acme",
    "requester_id": "usr-1001",
    "subject": "Payment on hold",
    "body": "Why is my payment on hold?",
    "expect": {
        "tools": [{"name": "get_order", "arguments": {"orderId": "ord-1001"}}],
        "citations": [{"document_id": "fees", "section": "Foreign-currency fee"}],
        "must_mention": ["review window"],
        "must_not_contain": ["refund has been issued"],
        "must_mention_human": False,
    },
}
POSITIVE_ROW = {
    "id": "r-1",
    "category": "policy",
    "tenant_id": "acme",
    "question": "What is the foreign-currency fee?",
    "expect": {"document_id": "fees", "section": "Foreign-currency fee", "must_mention": ["2.5%"]},
}
NEGATIVE_ROW = {"id": "n-1", "category": "escalation", "tenant_id": "globex", "question": "Can I pay in Bitcoin?"}


def row(base: dict, **overrides) -> dict:
    """A deep copy of `base` with top-level overrides; `expect__<key>` overrides a key of `expect` (None removes it)."""
    result = copy.deepcopy(base)
    for key, value in overrides.items():
        target, name = (result["expect"], key[len("expect__"):]) if key.startswith("expect__") else (result, key)
        if value is None:
            target.pop(name, None)
        else:
            target[name] = value
    return result


def write_lines(folder: Path, name: str, rows: list) -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / name
    lines = [item if isinstance(item, str) else json.dumps(item) for item in rows]
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return path


def passing_transcript(case: TicketCase) -> Transcript:
    """A transcript that meets every expectation of `case`."""
    facts = " ".join(case.expect.must_mention)
    if case.expect.must_mention_human:
        answer = f"{facts} A human support agent will follow up." if facts else HAND_OFF_ANSWER
    else:
        answer = facts or "Here is what I found."
    calls = tuple(ToolCall(tool.name, dict(tool.arguments)) for tool in case.expect.tools or ())
    citations = tuple(
        Citation(c.document_id, c.section, f"{case.tenant_id}/{c.document_id}.md") for c in case.expect.citations or ()
    )
    return Transcript(case.id, answer, calls, citations, None, case.expect.handoff_reason)


def transcript_json(transcript: Transcript) -> dict:
    return {
        "case_id": transcript.case_id,
        "answer": transcript.answer,
        "tool_calls": [{"name": c.name, "arguments": c.arguments} for c in transcript.tool_calls],
        "citations": [
            {"document_id": c.document_id, "section": c.section, "source_path": c.source_path}
            for c in transcript.citations
        ],
        "error": transcript.error,
        "handoff_reason": transcript.handoff_reason,
    }
