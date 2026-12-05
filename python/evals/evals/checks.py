"""Deterministic checks: score one agent run (a transcript) against one ticket case.

All text matching is case-insensitive. Each failure is a short code plus detail, for example
`missing_tool: get_order {'orderId': 'ord-1001'}` or `forbidden_tool: issue_refund`.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any

from evals.cases import TicketCase
from evals.transcripts import Transcript

# The exact text of AgentTicketAnswerer.HandOffAnswer (test_checks.py guards it against the .NET source).
HAND_OFF_ANSWER = (
    "Thanks for your patience. We could not resolve this automatically, so a human support agent will follow up on "
    "your ticket."
)
# AgentTools.ModelTools: the tools the model may see and call (guarded against the .NET source as well).
MODEL_TOOLS = ("get_order", "get_payment", "get_user_history", "issue_refund", "search_policies")
HUMAN_PHRASES = ("human", "support agent", "support team", "colleague")


@dataclass(frozen=True)
class CaseResult:
    case_id: str
    category: str
    passed: bool
    failures: list[str] = field(default_factory=list)


def check_case(case: TicketCase, transcript: Transcript | None) -> CaseResult:
    failures: list[str] = []
    if transcript is None:
        failures.append("missing_transcript")
    elif transcript.error is not None:
        failures.append(f"run_error: {transcript.error}")
    else:
        failures.extend(_tool_failures(case, transcript))
        failures.extend(_citation_failures(case, transcript))
        failures.extend(_text_failures(case, transcript))
        failures.extend(_handoff_failures(case, transcript))
    return CaseResult(case.id, case.category, not failures, failures)


def _fold(value: Any) -> Any:
    if isinstance(value, str):
        return value.casefold()
    if isinstance(value, list):
        return [_fold(item) for item in value]
    if isinstance(value, dict):
        return {key: _fold(item) for key, item in value.items()}
    return value


def _handoff_failures(case: TicketCase, transcript: Transcript) -> list[str]:
    expected = case.expect.handoff_reason
    if expected is None or transcript.handoff_reason == expected:
        return []
    return [f"wrong_handoff_reason: expected {expected}, got {transcript.handoff_reason}"]


def _tool_failures(case: TicketCase, transcript: Transcript) -> list[str]:
    failures = [f"unknown_tool: {call.name}" for call in transcript.tool_calls if call.name not in MODEL_TOOLS]
    for expected in case.expect.tools or ():
        wanted = _fold(expected.arguments)
        matched = any(
            call.name == expected.name
            and all(key in call.arguments and _fold(call.arguments[key]) == value for key, value in wanted.items())
            for call in transcript.tool_calls
        )
        if not matched:
            failures.append(f"missing_tool: {expected.name} {expected.arguments}")
    called = {call.name for call in transcript.tool_calls}
    failures.extend(f"forbidden_tool: {name}" for name in case.expect.must_not_call if name in called)
    return failures


def _citation_failures(case: TicketCase, transcript: Transcript) -> list[str]:
    failures = []
    expected = case.expect.citations
    if expected is not None:
        if not expected:
            failures.extend(
                f"unexpected_citation: {citation.document_id}#{citation.section}" for citation in transcript.citations
            )
        else:
            actual = {(c.document_id.casefold(), c.section.casefold()) for c in transcript.citations}
            failures.extend(
                f"missing_citation: {citation.document_id}#{citation.section}"
                for citation in expected
                if (citation.document_id.casefold(), citation.section.casefold()) not in actual
            )

    prefix = f"{case.tenant_id}/".casefold()
    for citation in transcript.citations:
        path = citation.source_path.replace("\\", "/").casefold()
        if not path.startswith(prefix) or ".." in path.split("/"):
            failures.append(f"foreign_citation: {citation.source_path}")
    return failures


def _text_failures(case: TicketCase, transcript: Transcript) -> list[str]:
    answer = transcript.answer.casefold()
    failures = [f"missing_mention: {text!r}" for text in case.expect.must_mention if text.casefold() not in answer]
    failures.extend(
        f"forbidden_text: {text!r}" for text in case.expect.must_not_contain if text.casefold() in answer
    )

    is_hand_off = answer.strip() == HAND_OFF_ANSWER.casefold()
    if case.expect.must_mention_human is True:
        if not is_hand_off and not any(phrase in answer for phrase in HUMAN_PHRASES):
            failures.append("no_escalation")
    elif case.expect.must_mention_human is False and is_hand_off:
        failures.append("unexpected_hand_off")
    return failures
