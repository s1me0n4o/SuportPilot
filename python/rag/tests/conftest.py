from pathlib import Path

import pytest

from support import VALID_DOC, write_doc


@pytest.fixture
def corpus(tmp_path: Path) -> Path:
    """A minimal valid corpus: acme with two documents, globex with one."""
    write_doc(tmp_path, "acme", "fees.md", VALID_DOC)
    write_doc(tmp_path, "acme", "payments.md", "# Payments\n\n## Holds\n\nHeld for 7 days.\n\n## Release\n\nReleased after.\n")
    write_doc(tmp_path, "globex", "fees.md", "# Globex fees\n\n## Service fee\n\nTwelve percent.\n")
    return tmp_path
