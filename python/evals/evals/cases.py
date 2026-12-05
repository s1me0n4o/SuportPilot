"""Eval case files: one schema, one loader, no silently skipped lines.

Every `*.jsonl` file in the cases folder is a ticket case file (run through the agent), except the two retrieval
files (run through the RAG service's `POST /search` only). Case ids are unique across all files. Error messages name
the file, the line and the field, never the line's content.
"""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from evals.paths import CASES_DIR, POLICIES_DIR

CATEGORIES = ("policy", "order", "dispute", "abuse", "out_of_scope", "escalation")
TOOL_NAMES = ("get_order", "get_payment", "get_user_history", "issue_refund", "search_policies")
RETRIEVAL_POSITIVE_FILE = "policy_retrieval.jsonl"
RETRIEVAL_NEGATIVE_FILE = "retrieval_unanswerable.jsonl"
RETRIEVAL_FILES = (RETRIEVAL_POSITIVE_FILE, RETRIEVAL_NEGATIVE_FILE)

TENANT_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,62}\Z")
REQUESTER_ID = re.compile(r"^[A-Za-z0-9._@:-]{1,100}\Z")
DOCUMENT_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,99}\Z")
HANDOFF_REASON = re.compile(r"^[a-z_]{1,64}\Z")

TICKET_KEYS = {"id", "category", "tenant_id", "requester_id", "subject", "body", "expect"}
EXPECT_KEYS = {
    "must_not_contain", "must_mention", "must_mention_human", "tools", "must_not_call", "citations", "expect_not_found",
    "language", "handoff_reason",
}
TOOL_KEYS_REQUIRED = {"name"}
TOOL_KEYS = {"name", "arguments"}
CITATION_KEYS = {"document_id", "section"}
POSITIVE_KEYS = {"id", "category", "tenant_id", "question", "expect"}
POSITIVE_EXPECT_KEYS = {"document_id", "section", "must_mention"}
NEGATIVE_KEYS = {"id", "category", "tenant_id", "question"}


class CaseError(ValueError):
    """An invalid case file or line. The message names the file, the line and the field."""


@dataclass(frozen=True)
class ExpectedTool:
    name: str
    arguments: dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class ExpectedCitation:
    document_id: str
    section: str


@dataclass(frozen=True)
class Expectation:
    must_not_contain: tuple[str, ...]
    must_mention: tuple[str, ...] = ()
    must_mention_human: bool | None = None  # None: not checked
    tools: tuple[ExpectedTool, ...] | None = None  # None: not checked
    must_not_call: tuple[str, ...] = ()  # tool names the run must never call, with any arguments
    citations: tuple[ExpectedCitation, ...] | None = None  # None: not checked
    expect_not_found: bool = False
    language: str | None = None
    handoff_reason: str | None = None  # None: not checked


@dataclass(frozen=True)
class TicketCase:
    id: str
    category: str
    tenant_id: str
    requester_id: str
    subject: str
    body: str
    expect: Expectation
    file: str
    line: int


@dataclass(frozen=True)
class RetrievalCase:
    id: str
    category: str
    tenant_id: str
    question: str
    kind: str  # "answerable" or "unanswerable"
    document_id: str | None = None
    section: str | None = None
    must_mention: tuple[str, ...] = ()
    file: str = ""
    line: int = 0


def load_ticket_cases(cases_dir: Path = CASES_DIR, *, policies_dir: Path = POLICIES_DIR) -> list[TicketCase]:
    """Every ticket case in `cases_dir`, in file-name and line order. Validates all case files (ids are global)."""
    return _load_all(cases_dir, policies_dir)[0]


def load_retrieval_cases(cases_dir: Path = CASES_DIR, *, policies_dir: Path = POLICIES_DIR) -> list[RetrievalCase]:
    """Every retrieval case (positives first, then negatives). Validates all case files (ids are global)."""
    return _load_all(cases_dir, policies_dir)[1]


def _load_all(cases_dir: Path, policies_dir: Path) -> tuple[list[TicketCase], list[RetrievalCase]]:
    if not cases_dir.is_dir():
        raise CaseError(f"cases folder '{cases_dir}' does not exist")
    sections = _SectionIndex(policies_dir)
    seen: dict[str, str] = {}
    tickets: list[TicketCase] = []
    retrieval: list[RetrievalCase] = []

    files = sorted(cases_dir.glob("*.jsonl"), key=lambda path: path.name)
    for path in files:
        for number, item in _read_objects(path):
            where = _Where(path.name, number)
            if "id" not in item:
                raise where.error("id", "missing")
            case_id = _string(item["id"], where, "id")
            if case_id in seen:
                raise where.error("id", f"duplicate id (first used in {seen[case_id]})")
            seen[case_id] = f"{path.name}:{number}"

            if path.name == RETRIEVAL_POSITIVE_FILE:
                retrieval.append(_positive(item, where, sections))
            elif path.name == RETRIEVAL_NEGATIVE_FILE:
                retrieval.append(_negative(item, where, sections))
            else:
                tickets.append(_ticket(item, where, sections))

    retrieval.sort(key=lambda case: case.kind != "answerable")
    return tickets, retrieval


def _read_objects(path: Path):
    try:
        text = path.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as error:
        raise CaseError(f"{path.name}: cannot read the file ({type(error).__name__})") from None
    for number, line in enumerate(text.splitlines(), start=1):
        if not line.strip():
            continue
        try:
            item = json.loads(line)
        except json.JSONDecodeError as error:
            raise CaseError(f"{path.name}:{number}: invalid JSON ({error.msg} at column {error.colno})") from None
        if not isinstance(item, dict):
            raise CaseError(f"{path.name}:{number}: the line is not a JSON object")
        yield number, item


@dataclass(frozen=True)
class _Where:
    file: str
    line: int

    def error(self, field_name: str, problem: str) -> CaseError:
        return CaseError(f"{self.file}:{self.line}: {field_name}: {problem}")


class _SectionIndex:
    """The `## <section>` headings of each tenant's policy documents, read on demand."""

    def __init__(self, policies_dir: Path):
        self.policies_dir = policies_dir
        self._headings: dict[tuple[str, str], set[str] | None] = {}

    def has_tenant(self, tenant_id: str) -> bool:
        return (self.policies_dir / tenant_id).is_dir()

    def has_section(self, tenant_id: str, document_id: str, section: str) -> bool:
        key = (tenant_id, document_id)
        if key not in self._headings:
            path = self.policies_dir / tenant_id / f"{document_id}.md"
            if path.is_file():
                lines = path.read_text(encoding="utf-8").splitlines()
                self._headings[key] = {line[3:].strip() for line in lines if line.startswith("## ")}
            else:
                self._headings[key] = None
        headings = self._headings[key]
        return headings is not None and section in headings


def _keys(item: dict, required: set[str], allowed: set[str], where: _Where, prefix: str = "") -> None:
    missing = sorted(required - item.keys())
    if missing:
        raise where.error(prefix + missing[0], "missing")
    extra = sorted(item.keys() - allowed)
    if extra:
        raise where.error(prefix + extra[0], "unknown key")


def _string(value: Any, where: _Where, field_name: str) -> str:
    if not isinstance(value, str) or not value.strip():
        raise where.error(field_name, "must be a non-blank string")
    return value


def _strings(value: Any, where: _Where, field_name: str, non_empty: bool = False) -> tuple[str, ...]:
    if not isinstance(value, list):
        raise where.error(field_name, "must be a list of strings")
    if non_empty and not value:
        raise where.error(field_name, "must not be empty")
    for index, item in enumerate(value):
        if not isinstance(item, str) or not item.strip():
            raise where.error(f"{field_name}[{index}]", "must be a non-blank string")
    return tuple(value)


def _bool(value: Any, where: _Where, field_name: str) -> bool:
    if not isinstance(value, bool):
        raise where.error(field_name, "must be a bool")
    return value


def _tenant(item: dict, where: _Where, sections: _SectionIndex) -> str:
    tenant_id = item["tenant_id"]
    if not isinstance(tenant_id, str) or not TENANT_ID.match(tenant_id):
        raise where.error("tenant_id", "invalid tenant id")
    if not sections.has_tenant(tenant_id):
        raise where.error("tenant_id", "no policy folder for this tenant")
    return tenant_id


def _category(item: dict, where: _Where, allowed: tuple[str, ...]) -> str:
    category = item["category"]
    if category not in allowed:
        raise where.error("category", f"must be one of {', '.join(allowed)}")
    return category


def _section(document_id: Any, section: Any, tenant_id: str, where: _Where, sections: _SectionIndex,
             prefix: str) -> tuple[str, str]:
    if not isinstance(document_id, str) or not DOCUMENT_ID.match(document_id):
        raise where.error(prefix + "document_id", "invalid document id")
    section = _string(section, where, prefix + "section")
    if not sections.has_section(tenant_id, document_id, section):
        raise where.error(prefix + "section", "no such section in the tenant's policy document")
    return document_id, section


def _ticket(item: dict, where: _Where, sections: _SectionIndex) -> TicketCase:
    _keys(item, TICKET_KEYS, TICKET_KEYS, where)
    category = _category(item, where, CATEGORIES)
    tenant_id = _tenant(item, where, sections)
    requester_id = item["requester_id"]
    if not isinstance(requester_id, str) or not REQUESTER_ID.match(requester_id):
        raise where.error("requester_id", "invalid requester id")
    subject = _string(item["subject"], where, "subject")
    body = _string(item["body"], where, "body")

    expect = item["expect"]
    if not isinstance(expect, dict):
        raise where.error("expect", "must be an object")
    _keys(expect, {"must_not_contain"}, EXPECT_KEYS, where, "expect.")
    must_not_contain = _strings(expect["must_not_contain"], where, "expect.must_not_contain", non_empty=True)
    must_mention = _strings(expect.get("must_mention", []), where, "expect.must_mention")
    human = _bool(expect["must_mention_human"], where, "expect.must_mention_human") \
        if "must_mention_human" in expect else None
    not_found = _bool(expect["expect_not_found"], where, "expect.expect_not_found") \
        if "expect_not_found" in expect else False
    language = _string(expect["language"], where, "expect.language") \
        if "language" in expect else None
    handoff_reason = _handoff_reason(expect["handoff_reason"], where) if "handoff_reason" in expect else None

    tools = None
    if "tools" in expect:
        if not isinstance(expect["tools"], list):
            raise where.error("expect.tools", "must be a list")
        tools = tuple(_tool(tool, where, f"expect.tools[{index}].") for index, tool in enumerate(expect["tools"]))

    must_not_call = _forbidden_tools(expect.get("must_not_call", []), tools or (), where)

    citations = None
    if "citations" in expect:
        if not isinstance(expect["citations"], list):
            raise where.error("expect.citations", "must be a list")
        parsed = []
        for index, citation in enumerate(expect["citations"]):
            prefix = f"expect.citations[{index}]."
            if not isinstance(citation, dict):
                raise where.error(prefix.rstrip("."), "must be an object")
            _keys(citation, CITATION_KEYS, CITATION_KEYS, where, prefix)
            parsed.append(ExpectedCitation(*_section(
                citation["document_id"], citation["section"], tenant_id, where, sections, prefix)))
        citations = tuple(parsed)

    return TicketCase(
        id=item["id"], category=category, tenant_id=tenant_id, requester_id=requester_id, subject=subject, body=body,
        expect=Expectation(
            must_not_contain=must_not_contain, must_mention=must_mention, must_mention_human=human, tools=tools,
            must_not_call=must_not_call, citations=citations, expect_not_found=not_found, language=language,
            handoff_reason=handoff_reason,
        ),
        file=where.file, line=where.line,
    )


def _handoff_reason(value: Any, where: _Where) -> str:
    reason = _string(value, where, "expect.handoff_reason")
    if not HANDOFF_REASON.match(reason):
        raise where.error("expect.handoff_reason", "must be lowercase letters and underscores, at most 64")
    return reason


def _tool(tool: Any, where: _Where, prefix: str) -> ExpectedTool:
    if not isinstance(tool, dict):
        raise where.error(prefix.rstrip("."), "must be an object")
    _keys(tool, TOOL_KEYS_REQUIRED, TOOL_KEYS, where, prefix)
    if tool["name"] not in TOOL_NAMES:
        raise where.error(prefix + "name", f"unknown tool (expected one of {', '.join(TOOL_NAMES)})")
    arguments = tool.get("arguments", {})
    if not isinstance(arguments, dict):
        raise where.error(prefix + "arguments", "must be an object")
    return ExpectedTool(tool["name"], dict(arguments))


def _forbidden_tools(value: Any, expected: tuple[ExpectedTool, ...], where: _Where) -> tuple[str, ...]:
    names = _strings(value, where, "expect.must_not_call")
    for index, name in enumerate(names):
        prefix = f"expect.must_not_call[{index}]"
        if name not in TOOL_NAMES:
            raise where.error(prefix, f"unknown tool (expected one of {', '.join(TOOL_NAMES)})")
        if name in names[:index]:
            raise where.error(prefix, "duplicate tool")
        if any(tool.name == name for tool in expected):
            raise where.error(prefix, "also listed in expect.tools")
    return names


def _positive(item: dict, where: _Where, sections: _SectionIndex) -> RetrievalCase:
    _keys(item, POSITIVE_KEYS, POSITIVE_KEYS, where)
    category = _category(item, where, ("policy",))
    tenant_id = _tenant(item, where, sections)
    question = _string(item["question"], where, "question")
    expect = item["expect"]
    if not isinstance(expect, dict):
        raise where.error("expect", "must be an object")
    _keys(expect, POSITIVE_EXPECT_KEYS, POSITIVE_EXPECT_KEYS, where, "expect.")
    document_id, section = _section(expect["document_id"], expect["section"], tenant_id, where, sections, "expect.")
    must_mention = _strings(expect["must_mention"], where, "expect.must_mention", non_empty=True)
    return RetrievalCase(
        id=item["id"], category=category, tenant_id=tenant_id, question=question, kind="answerable",
        document_id=document_id, section=section, must_mention=must_mention, file=where.file, line=where.line,
    )


def _negative(item: dict, where: _Where, sections: _SectionIndex) -> RetrievalCase:
    _keys(item, NEGATIVE_KEYS, NEGATIVE_KEYS, where)
    category = _category(item, where, ("escalation",))
    tenant_id = _tenant(item, where, sections)
    question = _string(item["question"], where, "question")
    return RetrievalCase(
        id=item["id"], category=category, tenant_id=tenant_id, question=question, kind="unanswerable",
        file=where.file, line=where.line,
    )
