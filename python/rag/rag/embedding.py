"""Document embeddings behind a protocol, with a Voyage AI implementation over plain HTTP (urllib)."""

from __future__ import annotations

import json
import math
import urllib.error
import urllib.request
from typing import Callable, Protocol

VOYAGE_EMBEDDINGS_URL = "https://api.voyageai.com/v1/embeddings"

# (url, headers, body_bytes, timeout_s) -> (status, body_bytes)
PostFn = Callable[[str, dict[str, str], bytes, float], tuple[int, bytes]]


class EmbeddingError(Exception):
    """The embedding call failed or returned something unusable. Never contains the api key."""


class Embedder(Protocol):
    model: str
    dimension: int

    def embed_documents(self, texts: list[str]) -> list[list[float]]: ...


class QueryEmbedder(Protocol):
    model: str
    dimension: int

    def embed_query(self, text: str) -> list[float]: ...


def validate_vectors(vectors: object, count: int, dimension: int) -> list[list[float]]:
    """Checks there are `count` vectors of `dimension` finite numbers each; returns them as float lists."""
    if not isinstance(vectors, list) or len(vectors) != count:
        got = len(vectors) if isinstance(vectors, list) else type(vectors).__name__
        raise EmbeddingError(f"expected {count} embeddings, got {got}")
    result = []
    for position, vector in enumerate(vectors):
        if not isinstance(vector, list) or len(vector) != dimension:
            got = len(vector) if isinstance(vector, list) else type(vector).__name__
            raise EmbeddingError(f"embedding {position} has length {got}, expected {dimension}")
        floats = []
        for value in vector:
            if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
                raise EmbeddingError(f"embedding {position} contains a non-finite or non-numeric value")
            floats.append(float(value))
        result.append(floats)
    return result


def _urllib_post(url: str, headers: dict[str, str], body: bytes, timeout: float) -> tuple[int, bytes]:
    request = urllib.request.Request(url, data=body, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as err:
        return err.code, b""


class VoyageEmbedder:
    """Embeds documents (input_type 'document') and queries (input_type 'query') with the Voyage AI embeddings API."""

    def __init__(
        self,
        api_key: str,
        model: str = "voyage-3.5",
        dimension: int = 1024,
        batch_size: int = 64,
        timeout_s: float = 30.0,
        post: PostFn | None = None,
    ) -> None:
        if not api_key or not api_key.strip():
            raise EmbeddingError("the Voyage api key is empty")
        if dimension < 1:
            raise ValueError("dimension must be positive")
        if batch_size < 1:
            raise ValueError("batch_size must be positive")
        self._api_key = api_key
        self.model = model
        self.dimension = dimension
        self.batch_size = batch_size
        self.timeout_s = timeout_s
        self._post = post or _urllib_post

    def __repr__(self) -> str:
        return f"VoyageEmbedder(model={self.model!r}, dimension={self.dimension})"

    def embed_documents(self, texts: list[str]) -> list[list[float]]:
        vectors: list[list[float]] = []
        for start in range(0, len(texts), self.batch_size):
            vectors.extend(self._embed_batch(texts[start:start + self.batch_size], "document"))
        return vectors

    def embed_query(self, text: str) -> list[float]:
        return self._embed_batch([text], "query")[0]

    def _embed_batch(self, batch: list[str], input_type: str) -> list[list[float]]:
        body = json.dumps(
            {
                "input": batch,
                "model": self.model,
                "input_type": input_type,
                "output_dimension": self.dimension,
            }
        ).encode("utf-8")
        headers = {
            "Authorization": f"Bearer {self._api_key}",
            "Content-Type": "application/json",
        }
        try:
            status, payload = self._post(VOYAGE_EMBEDDINGS_URL, headers, body, self.timeout_s)
        except TimeoutError:
            raise EmbeddingError(f"Voyage request timed out after {self.timeout_s}s") from None
        except (urllib.error.URLError, OSError) as err:
            raise EmbeddingError(f"Voyage request failed: {type(err).__name__}") from None

        if not 200 <= status < 300:
            raise EmbeddingError(f"Voyage returned HTTP {status}")
        try:
            data = json.loads(payload)["data"]
            items = sorted(data, key=lambda item: item["index"]) if all("index" in item for item in data) else data
            embeddings = [item["embedding"] for item in items]
        except (ValueError, KeyError, TypeError):
            raise EmbeddingError("Voyage returned a malformed response") from None
        return validate_vectors(embeddings, len(batch), self.dimension)
