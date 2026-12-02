"""The transcript contract: what one agent run on one ticket case produced.

A transcripts file is JSONL, one object per run case:

    {"case_id": "...", "answer": "...", "tool_calls": [{"name": "get_order", "arguments": {"orderId": "ord-1001"}}],
     "citations": [{"document_id": "fees", "section": "Foreign-currency fee", "source_path": "acme/fees.md"}],
     "error": null, "handoff_reason": null}

`answer` is the final stored answer (including any `Sources:` list), `tool_calls` are in call order, `citations` are
the chunks the answer cites, and `error` is null or a short string when the run itself failed (timeout, exception).
`handoff_reason` is optional: null when the agent answered, or the loop's hand-off outcome code (for example
`limit_steps`, `no_confident_policy`, `invalid_citation`). The AgentWorker's `eval-run` command writes this format.
Error messages name the file, the line and the field, never the line's content.
"""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Iterable

TRANSCRIPT_KEYS = {"case_id", "answer", "tool_calls", "citations", "error"}
OPTIONAL_TRANSCRIPT_KEYS = {"handoff_reason"}
TOOL_CALL_KEYS = {"name", "arguments"}
CITATION_KEYS = {"document_id", "section", "source_path"}


class TranscriptError(ValueError):
    """An invalid transcripts file or line."""


@dataclass(frozen=True)
class ToolCall:
    name: str
    arguments: dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class Citation:
    document_id: str
    section: str
    source_path: str


@dataclass(frozen=True)
class Transcript:
    case_id: str
    answer: str
    tool_calls: tuple[ToolCall, ...] = ()
    citations: tuple[Citation, ...] = ()
    error: str | None = None
    handoff_reason: str | None = None


def load_transcripts(path: Path) -> dict[str, Transcript]:
    """case_id -> transcript. Raises TranscriptError on a missing file, invalid JSON, a wrong key or type, or a
    duplicate case_id."""
    try:
        text = path.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as error:
        raise TranscriptError(f"{path.name}: cannot read the file ({type(error).__name__})") from None

    transcripts: dict[str, Transcript] = {}
    for number, line in enumerate(text.splitlines(), start=1):
        if not line.strip():
            continue
        where = f"{path.name}:{number}"
        try:
            item = json.loads(line)
        except json.JSONDecodeError as error:
            raise TranscriptError(f"{where}: invalid JSON ({error.msg} at column {error.colno})") from None
        transcript = parse_transcript(item, where)
        if transcript.case_id in transcripts:
            raise TranscriptError(f"{where}: case_id: duplicate case_id")
        transcripts[transcript.case_id] = transcript
    return transcripts


def check_known(transcripts: dict[str, Transcript], case_ids: Iterable[str]) -> None:
    """Raises TranscriptError when a transcript's case_id matches no case."""
    unknown = sorted(set(transcripts) - set(case_ids))
    if unknown:
        raise TranscriptError(f"{len(unknown)} transcript(s) match no case: {', '.join(unknown)}")


def parse_transcript(item: Any, where: str) -> Transcript:
    if not isinstance(item, dict):
        raise TranscriptError(f"{where}: the line is not a JSON object")
    _keys(item, TRANSCRIPT_KEYS, TRANSCRIPT_KEYS | OPTIONAL_TRANSCRIPT_KEYS, where, "")
    case_id = item["case_id"]
    if not isinstance(case_id, str) or not case_id.strip():
        raise TranscriptError(f"{where}: case_id: must be a non-blank string")
    if not isinstance(item["answer"], str):
        raise TranscriptError(f"{where}: answer: must be a string")
    error = item["error"]
    if error is not None and (not isinstance(error, str) or not error.strip()):
        raise TranscriptError(f"{where}: error: must be null or a non-blank string")
    handoff_reason = item.get("handoff_reason")
    if handoff_reason is not None and (not isinstance(handoff_reason, str) or not handoff_reason.strip()):
        raise TranscriptError(f"{where}: handoff_reason: must be null or a non-blank string")

    if not isinstance(item["tool_calls"], list):
        raise TranscriptError(f"{where}: tool_calls: must be a list")
    calls = []
    for index, call in enumerate(item["tool_calls"]):
        prefix = f"tool_calls[{index}]"
        if not isinstance(call, dict):
            raise TranscriptError(f"{where}: {prefix}: must be an object")
        _keys(call, TOOL_CALL_KEYS, TOOL_CALL_KEYS, where, prefix + ".")
        if not isinstance(call["name"], str) or not call["name"].strip():
            raise TranscriptError(f"{where}: {prefix}.name: must be a non-blank string")
        if not isinstance(call["arguments"], dict):
            raise TranscriptError(f"{where}: {prefix}.arguments: must be an object")
        calls.append(ToolCall(call["name"], dict(call["arguments"])))

    if not isinstance(item["citations"], list):
        raise TranscriptError(f"{where}: citations: must be a list")
    citations = []
    for index, citation in enumerate(item["citations"]):
        prefix = f"citations[{index}]"
        if not isinstance(citation, dict):
            raise TranscriptError(f"{where}: {prefix}: must be an object")
        _keys(citation, CITATION_KEYS, CITATION_KEYS, where, prefix + ".")
        for key in ("document_id", "section", "source_path"):
            if not isinstance(citation[key], str) or not citation[key].strip():
                raise TranscriptError(f"{where}: {prefix}.{key}: must be a non-blank string")
        citations.append(Citation(citation["document_id"], citation["section"], citation["source_path"]))

    return Transcript(case_id, item["answer"], tuple(calls), tuple(citations), error, handoff_reason)


def _keys(item: dict, required: set[str], allowed: set[str], where: str, prefix: str) -> None:
    missing = sorted(required - item.keys())
    if missing:
        raise TranscriptError(f"{where}: {prefix}{missing[0]}: missing")
    extra = sorted(item.keys() - allowed)
    if extra:
        raise TranscriptError(f"{where}: {prefix}{extra[0]}: unknown key")
