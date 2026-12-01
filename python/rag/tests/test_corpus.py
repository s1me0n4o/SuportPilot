import os
from pathlib import Path

import pytest

from support import VALID_DOC, write_doc
from rag.corpus import MAX_FILE_BYTES, CorpusError, PolicyDocument, list_tenants, load_tenant


def test_loads_documents_sorted_with_metadata(corpus: Path):
    docs = load_tenant(corpus, "acme")

    assert [d.document_id for d in docs] == ["fees", "payments"]
    assert docs[0] == PolicyDocument(
        tenant_id="acme", document_id="fees", title="Fees", source_path="acme/fees.md", text=VALID_DOC
    )


def test_list_tenants_returns_folders_sorted_and_ignores_files(corpus: Path):
    (corpus / "README.txt").write_text("not a tenant")

    assert list_tenants(corpus) == ["acme", "globex"]


def test_list_tenants_rejects_invalid_folder_name(corpus: Path):
    (corpus / "Bad_Tenant").mkdir()

    with pytest.raises(CorpusError, match="Bad_Tenant"):
        list_tenants(corpus)


def test_list_tenants_missing_root_is_an_error(tmp_path: Path):
    with pytest.raises(CorpusError, match="does not exist"):
        list_tenants(tmp_path / "nope")


@pytest.mark.parametrize("tenant", ["Acme", "../acme", "acme/..", "", "-acme", "a" * 64, "ac me"])
def test_invalid_tenant_id(corpus: Path, tenant: str):
    with pytest.raises(CorpusError, match="invalid tenant id"):
        load_tenant(corpus, tenant)


def test_unknown_tenant_folder(corpus: Path):
    with pytest.raises(CorpusError, match="'initech'"):
        load_tenant(corpus, "initech")


@pytest.mark.parametrize("name", ["Rates.md", "my fees.md", "-fees.md", "fees_v2.md"])
def test_invalid_document_id(corpus: Path, name: str):
    write_doc(corpus, "acme", name, VALID_DOC)

    with pytest.raises(CorpusError, match=f"acme/{name}"):
        load_tenant(corpus, "acme")


def test_symlink_out_of_tenant_folder_is_rejected(corpus: Path, tmp_path_factory):
    outside = tmp_path_factory.mktemp("outside") / "secret.md"
    outside.write_text(VALID_DOC, encoding="utf-8")
    link = corpus / "acme" / "leak.md"
    try:
        os.symlink(outside, link)
    except (OSError, NotImplementedError):
        pytest.skip("symlinks cannot be created here")

    with pytest.raises(CorpusError, match="acme/leak.md"):
        load_tenant(corpus, "acme")


def test_symlink_inside_tenant_folder_is_also_rejected(corpus: Path):
    link = corpus / "acme" / "alias.md"
    try:
        os.symlink(corpus / "acme" / "fees.md", link)
    except (OSError, NotImplementedError):
        pytest.skip("symlinks cannot be created here")

    with pytest.raises(CorpusError, match="acme/alias.md"):
        load_tenant(corpus, "acme")


def test_symlinked_tenant_folder_is_rejected(corpus: Path, tmp_path_factory):
    outside = tmp_path_factory.mktemp("outside-tenant")
    write_doc(outside, "x", "fees.md", VALID_DOC)
    try:
        os.symlink(outside / "x", corpus / "initech", target_is_directory=True)
    except (OSError, NotImplementedError):
        pytest.skip("symlinks cannot be created here")

    with pytest.raises(CorpusError, match="initech"):
        load_tenant(corpus, "initech")


@pytest.mark.skipif(os.name != "nt", reason="directory junctions exist only on Windows")
def test_junctioned_tenant_folder_is_rejected(corpus: Path, tmp_path_factory):
    import _winapi

    outside = tmp_path_factory.mktemp("outside-junction")
    write_doc(outside, "x", "fees.md", VALID_DOC)
    _winapi.CreateJunction(str(outside / "x"), str(corpus / "initech"))

    with pytest.raises(CorpusError, match="initech"):
        load_tenant(corpus, "initech")


def test_file_over_256_kib_is_rejected(corpus: Path):
    write_doc(corpus, "acme", "big.md", "# Big\n\n" + "x" * MAX_FILE_BYTES)

    with pytest.raises(CorpusError, match="acme/big.md"):
        load_tenant(corpus, "acme")


def test_file_of_exactly_256_kib_is_accepted(corpus: Path):
    head = "# Big\n\n"
    write_doc(corpus, "acme", "big.md", head + "x" * (MAX_FILE_BYTES - len(head)))

    assert "big" in [d.document_id for d in load_tenant(corpus, "acme")]


def test_invalid_utf8_is_rejected(corpus: Path):
    write_doc(corpus, "acme", "latin.md", "# Caf\xe9\n\nText.\n".encode("latin-1"))

    with pytest.raises(CorpusError, match="acme/latin.md.*UTF-8"):
        load_tenant(corpus, "acme")


@pytest.mark.parametrize(
    "text",
    ["Intro without a title.\n\n## Section\n\nText.\n", "## Section\n\nText.\n", "#\n\nText.\n", "#Title\n\nText.\n"],
)
def test_missing_h1_is_rejected(corpus: Path, text: str):
    write_doc(corpus, "acme", "untitled.md", text)

    with pytest.raises(CorpusError, match="acme/untitled.md"):
        load_tenant(corpus, "acme")


def test_second_h1_is_rejected(corpus: Path):
    write_doc(corpus, "acme", "twice.md", "# One\n\nText.\n\n# Two\n\nMore.\n")

    with pytest.raises(CorpusError, match="acme/twice.md.*more than one"):
        load_tenant(corpus, "acme")


def test_blank_lines_before_h1_are_allowed(corpus: Path):
    write_doc(corpus, "acme", "spaced.md", "\n\n# Spaced\n\nText.\n")

    assert "spaced" in [d.document_id for d in load_tenant(corpus, "acme")]


@pytest.mark.parametrize("text", ["", "   \n\n", "# Title only\n\n  \n"])
def test_empty_document_is_rejected(corpus: Path, text: str):
    write_doc(corpus, "acme", "empty.md", text)

    with pytest.raises(CorpusError, match="acme/empty.md.*empty"):
        load_tenant(corpus, "acme")


def test_empty_tenant_folder_is_rejected(tmp_path: Path):
    (tmp_path / "acme").mkdir()

    with pytest.raises(CorpusError, match="'acme'.*no documents"):
        load_tenant(tmp_path, "acme")


def test_non_markdown_files_and_subfolders_are_ignored(corpus: Path):
    write_doc(corpus, "acme", "notes.txt", "not markdown")
    write_doc(corpus, "acme", "draft.MD.bak", "not markdown")
    write_doc(corpus / "acme", "archive", "old.md", VALID_DOC)
    (corpus / "acme" / "folder.md").mkdir()

    assert [d.document_id for d in load_tenant(corpus, "acme")] == ["fees", "payments"]


def test_folder_with_only_ignored_files_is_empty(tmp_path: Path):
    write_doc(tmp_path, "acme", "notes.txt", "not markdown")

    with pytest.raises(CorpusError, match="no documents"):
        load_tenant(tmp_path, "acme")


def test_crlf_and_bom_are_normalized(corpus: Path):
    write_doc(corpus, "acme", "windows.md", "﻿# Windows\r\n\r\nText.\r\n".encode("utf-8"))

    doc = next(d for d in load_tenant(corpus, "acme") if d.document_id == "windows")

    assert doc.title == "Windows"
    assert "\r" not in doc.text
