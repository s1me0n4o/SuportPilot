"""Splits a policy document into chunks: by '## ' section, then paragraphs packed up to a size cap."""

from __future__ import annotations

import re
from dataclasses import dataclass

from rag.corpus import PolicyDocument

MIN_MAX_CHARS = 100
_PARAGRAPH_BREAK = re.compile(r"\n[ \t]*\n")


@dataclass(frozen=True)
class Chunk:
    tenant_id: str
    document_id: str
    chunk_index: int
    title: str
    section: str
    source_path: str
    content: str


def chunk_document(doc: PolicyDocument, max_chars: int = 1200) -> list[Chunk]:
    """The document's chunks, numbered 0..n-1. Every chunk's content is at most max_chars long."""
    if max_chars < MIN_MAX_CHARS:
        raise ValueError(f"max_chars must be at least {MIN_MAX_CHARS}, got {max_chars}")

    chunks: list[Chunk] = []
    for section, body in _sections(doc.text):
        for content in _pack(_paragraphs(body), max_chars):
            chunks.append(
                Chunk(
                    tenant_id=doc.tenant_id,
                    document_id=doc.document_id,
                    chunk_index=len(chunks),
                    title=doc.title,
                    section=section,
                    source_path=doc.source_path,
                    content=content,
                )
            )
    return chunks


def embedding_text(chunk: Chunk) -> str:
    """The text sent to the embedder: the heading path, then the content."""
    heading = f"{chunk.title} - {chunk.section}" if chunk.section else chunk.title
    return f"{heading}\n\n{chunk.content}"


def _sections(text: str) -> list[tuple[str, str]]:
    """(section, body) pairs in order. The text between the H1 and the first '## ' is section ''."""
    lines = text.replace("\r\n", "\n").split("\n")
    sections: list[tuple[str, list[str]]] = [("", [])]
    seen_title = False
    for line in lines:
        if not seen_title and line.startswith("# "):
            seen_title = True
            continue
        if line.startswith("## "):
            sections.append((line[3:].strip(), []))
        else:
            sections[-1][1].append(line)
    return [(name, "\n".join(body)) for name, body in sections]


def _paragraphs(body: str) -> list[str]:
    return [p.strip() for p in _PARAGRAPH_BREAK.split(body) if p.strip()]


def _pack(paragraphs: list[str], max_chars: int) -> list[str]:
    chunks: list[str] = []
    current = ""
    for paragraph in paragraphs:
        for piece in _split_long(paragraph, max_chars):
            if current and len(current) + 2 + len(piece) <= max_chars:
                current = f"{current}\n\n{piece}"
            else:
                if current:
                    chunks.append(current)
                current = piece
    if current:
        chunks.append(current)
    return chunks


def _split_long(text: str, max_chars: int) -> list[str]:
    """Splits text into pieces of at most max_chars, at the last whitespace before the limit (hard cut if none)."""
    pieces: list[str] = []
    while len(text) > max_chars:
        cut = max((i for i in range(1, max_chars + 1) if text[i].isspace()), default=None)
        if cut is None:
            piece, text = text[:max_chars], text[max_chars:]
        else:
            piece, text = text[:cut].rstrip(), text[cut:].lstrip()
        pieces.append(piece)
    if text:
        pieces.append(text)
    return pieces
