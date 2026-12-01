"""Loads the per-tenant policy corpus: data/policies/<tenant>/<document-id>.md."""

from __future__ import annotations

import re
from dataclasses import dataclass
from pathlib import Path

SLUG_PATTERN = re.compile(r"^[a-z0-9][a-z0-9-]{0,62}$")
MAX_FILE_BYTES = 256 * 1024


class CorpusError(Exception):
    """The corpus on disk is missing or invalid. The message names the offending file or folder."""


@dataclass(frozen=True)
class PolicyDocument:
    tenant_id: str
    document_id: str
    title: str
    source_path: str
    text: str


def is_valid_slug(value: str) -> bool:
    return bool(SLUG_PATTERN.fullmatch(value))


def list_tenants(root: Path) -> list[str]:
    """The tenant folders directly under root, sorted. Files are ignored; an invalid folder name is an error."""
    root = Path(root)
    if not root.is_dir():
        raise CorpusError(f"policies folder '{root}' does not exist")
    tenants = []
    for entry in root.iterdir():
        if not entry.is_dir():
            continue
        if not is_valid_slug(entry.name):
            raise CorpusError(f"'{entry.name}': invalid tenant id")
        tenants.append(entry.name)
    return sorted(tenants)


def load_tenant(root: Path, tenant_id: str) -> list[PolicyDocument]:
    """Every *.md document directly in root/<tenant_id>, sorted by document_id.

    Raises CorpusError for an invalid or missing tenant, an invalid document, or a tenant with no documents.
    """
    root = Path(root)
    if not is_valid_slug(tenant_id):
        raise CorpusError(f"'{tenant_id}': invalid tenant id")
    tenant_dir = root / tenant_id
    if tenant_dir.is_symlink() or tenant_dir.is_junction():
        raise CorpusError(f"'{tenant_id}': tenant folder must not be a symlink")
    if not tenant_dir.is_dir():
        raise CorpusError(f"'{tenant_id}': tenant folder not found under '{root}'")
    resolved_dir = tenant_dir.resolve()
    if resolved_dir.parent != root.resolve():
        raise CorpusError(f"'{tenant_id}': tenant folder resolves outside '{root}'")

    documents = []
    for path in tenant_dir.iterdir():
        if path.suffix != ".md":
            continue
        name = f"{tenant_id}/{path.name}"
        if path.is_symlink():
            raise CorpusError(f"'{name}': symlinks are not allowed")
        if path.is_dir():
            continue
        if path.resolve().parent != resolved_dir:
            raise CorpusError(f"'{name}': resolves outside the tenant folder")
        documents.append(_load_document(path, tenant_id, name))

    if not documents:
        raise CorpusError(f"'{tenant_id}': tenant folder has no documents")
    return sorted(documents, key=lambda doc: doc.document_id)


def _load_document(path: Path, tenant_id: str, name: str) -> PolicyDocument:
    document_id = path.stem
    if not is_valid_slug(document_id):
        raise CorpusError(f"'{name}': invalid document id")
    if path.stat().st_size > MAX_FILE_BYTES:
        raise CorpusError(f"'{name}': larger than {MAX_FILE_BYTES} bytes")
    data = path.read_bytes()
    if len(data) > MAX_FILE_BYTES:
        raise CorpusError(f"'{name}': larger than {MAX_FILE_BYTES} bytes")
    try:
        text = data.decode("utf-8-sig")
    except UnicodeDecodeError:
        raise CorpusError(f"'{name}': not valid UTF-8") from None
    text = text.replace("\r\n", "\n").replace("\r", "\n")

    if not text.strip():
        raise CorpusError(f"'{name}': empty document")
    lines = text.split("\n")
    first = next(i for i, line in enumerate(lines) if line.strip())
    title = _h1(lines[first])
    if not title:
        raise CorpusError(f"'{name}': the first line must be a '# ' title")
    if any(_h1(line) is not None for line in lines[first + 1:]):
        raise CorpusError(f"'{name}': more than one '# ' title")
    if not "\n".join(lines[first + 1:]).strip():
        raise CorpusError(f"'{name}': empty document (title only)")

    return PolicyDocument(
        tenant_id=tenant_id,
        document_id=document_id,
        title=title,
        source_path=name,
        text=text,
    )


def _h1(line: str) -> str | None:
    """The title when the line is a '# ' heading, otherwise None."""
    if line.startswith("# "):
        return line[2:].strip()
    if line.rstrip() == "#":
        return ""
    return None
