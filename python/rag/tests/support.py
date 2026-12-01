"""Shared test helpers: repo paths and corpus writers."""

from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
POLICIES = REPO_ROOT / "data" / "policies"
EVAL_CASES = REPO_ROOT / "python" / "evals" / "cases"


def write_doc(root: Path, tenant: str, name: str, text: str | bytes) -> Path:
    folder = root / tenant
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / name
    if isinstance(text, bytes):
        path.write_bytes(text)
    else:
        path.write_text(text, encoding="utf-8", newline="\n")
    return path


VALID_DOC = "# Fees\n\nIntro text.\n\n## Service fee\n\nTen percent.\n"


class FakeEmbedder:
    """Deterministic embeddings: [len(text), position in the call, 1.0, ...]. Can be told to fail."""

    def __init__(self, dimension: int = 4, model: str = "fake-embed", fail: Exception | None = None):
        self.model = model
        self.dimension = dimension
        self.fail = fail
        self.calls: list[list[str]] = []

    def embed_documents(self, texts: list[str]) -> list[list[float]]:
        self.calls.append(list(texts))
        if self.fail is not None:
            raise self.fail
        return [[float(len(t)), float(i)] + [1.0] * (self.dimension - 2) for i, t in enumerate(texts)]


class FakeStore:
    """In-memory ChunkStore keyed by tenant."""

    def __init__(self, fail: Exception | None = None):
        self.rows: dict[str, list] = {}
        self.calls: list[str] = []
        self.fail = fail

    def replace_tenant(self, tenant_id: str, chunks: list) -> None:
        self.calls.append(tenant_id)
        if self.fail is not None:
            raise self.fail
        self.rows[tenant_id] = list(chunks)
