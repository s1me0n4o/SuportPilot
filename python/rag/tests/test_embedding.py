import json
import math
import urllib.error

import pytest

from rag.embedding import VOYAGE_EMBEDDINGS_URL, EmbeddingError, VoyageEmbedder

API_KEY = "pa-test-secret-key-123"


class FakePost:
    """Records every request and answers with one vector per input: [index, len(text), 0, ...]."""

    def __init__(self, dimension: int = 4, respond=None):
        self.dimension = dimension
        self.calls: list[dict] = []
        self.respond = respond

    def __call__(self, url, headers, body, timeout):
        request = json.loads(body)
        self.calls.append({"url": url, "headers": headers, "body": request, "timeout": timeout})
        if self.respond is not None:
            return self.respond(request)
        data = [
            {"object": "embedding", "index": i, "embedding": [float(i), float(len(text))] + [0.0] * (self.dimension - 2)}
            for i, text in enumerate(request["input"])
        ]
        return 200, json.dumps({"object": "list", "data": data, "model": request["model"]}).encode()


def embedder(post, **kwargs) -> VoyageEmbedder:
    kwargs.setdefault("dimension", 4)
    return VoyageEmbedder(API_KEY, post=post, **kwargs)


def test_request_shape():
    post = FakePost()

    vectors = embedder(post, timeout_s=12.5).embed_documents(["alpha", "be"])

    assert len(post.calls) == 1
    call = post.calls[0]
    assert call["url"] == VOYAGE_EMBEDDINGS_URL == "https://api.voyageai.com/v1/embeddings"
    assert call["headers"]["Authorization"] == f"Bearer {API_KEY}"
    assert call["headers"]["Content-Type"] == "application/json"
    assert call["body"] == {"input": ["alpha", "be"], "model": "voyage-3.5", "input_type": "document", "output_dimension": 4}
    assert call["timeout"] == 12.5
    assert vectors == [[0.0, 5.0, 0.0, 0.0], [1.0, 2.0, 0.0, 0.0]]


def test_defaults_are_voyage_3_5_at_1024():
    e = VoyageEmbedder(API_KEY, post=FakePost(1024))

    assert (e.model, e.dimension, e.batch_size, e.timeout_s) == ("voyage-3.5", 1024, 64, 30.0)
    assert len(e.embed_documents(["x"])[0]) == 1024


def test_batches_preserve_order():
    post = FakePost()
    texts = [f"t{i}" * (i + 1) for i in range(7)]

    vectors = embedder(post, batch_size=3).embed_documents(texts)

    assert [c["body"]["input"] for c in post.calls] == [texts[0:3], texts[3:6], texts[6:7]]
    assert [v[1] for v in vectors] == [float(len(t)) for t in texts]


def test_response_out_of_index_order_is_reordered():
    def respond(request):
        data = [{"index": i, "embedding": [float(i)] * 4} for i in range(len(request["input"]))]
        return 200, json.dumps({"data": list(reversed(data))}).encode()

    vectors = embedder(FakePost(respond=respond)).embed_documents(["a", "b", "c"])

    assert [v[0] for v in vectors] == [0.0, 1.0, 2.0]


def test_empty_input_makes_no_request():
    post = FakePost()

    assert embedder(post).embed_documents([]) == []
    assert post.calls == []


def test_repr_hides_api_key():
    assert API_KEY not in repr(embedder(FakePost()))


@pytest.mark.parametrize("key", ["", "   "])
def test_empty_api_key_is_rejected(key: str):
    with pytest.raises(EmbeddingError):
        VoyageEmbedder(key, post=FakePost())


def expect_error(post, match: str, texts=("a", "b")) -> EmbeddingError:
    with pytest.raises(EmbeddingError, match=match) as info:
        embedder(post).embed_documents(list(texts))
    assert API_KEY not in str(info.value)
    assert API_KEY not in repr(info.value)
    return info.value


def test_timeout_raises():
    def post(url, headers, body, timeout):
        raise TimeoutError(f"timed out sending {headers['Authorization']}")

    expect_error(post, "timed out")


def test_url_error_raises():
    def post(url, headers, body, timeout):
        raise urllib.error.URLError(f"connection refused for {headers['Authorization']}")

    expect_error(post, "request failed")


@pytest.mark.parametrize("status", [400, 401, 429, 500, 503, 302])
def test_non_2xx_raises(status: int):
    expect_error(lambda *a: (status, f'{{"detail": "bad key {API_KEY}"}}'.encode()), f"HTTP {status}")


@pytest.mark.parametrize(
    "body",
    [b"not json", b"{}", b'{"data": "x"}', b'{"data": [{"no_embedding": 1}]}', b'{"data": [1, 2]}', b"[]"],
)
def test_malformed_json_raises(body: bytes):
    expect_error(lambda *a: (200, body), "malformed")


def test_wrong_vector_count_raises():
    expect_error(lambda *a: (200, json.dumps({"data": [{"index": 0, "embedding": [0.0] * 4}]}).encode()), "expected 2")


def test_wrong_dimension_raises():
    body = json.dumps({"data": [{"index": i, "embedding": [0.0] * 3} for i in range(2)]}).encode()

    expect_error(lambda *a: (200, body), "length 3, expected 4")


@pytest.mark.parametrize("bad", [math.nan, math.inf, -math.inf, "1.0", None, True])
def test_non_finite_values_raise(bad):
    # json.dumps writes NaN/Infinity tokens, which json.loads accepts: the check must catch them.
    body = json.dumps({"data": [{"index": 0, "embedding": [0.0, 0.0, 0.0, 0.0]}, {"index": 1, "embedding": [0.0, bad, 0.0, 0.0]}]}).encode()

    expect_error(lambda *a: (200, body), "non-finite")


def test_default_post_maps_http_error_to_status(monkeypatch):
    import rag.embedding as embedding

    def urlopen(request, timeout):
        assert request.get_header("Authorization") == f"Bearer {API_KEY}"
        raise urllib.error.HTTPError(request.full_url, 401, "Unauthorized", {}, None)

    monkeypatch.setattr(embedding.urllib.request, "urlopen", urlopen)

    with pytest.raises(EmbeddingError, match="HTTP 401") as info:
        VoyageEmbedder(API_KEY).embed_documents(["a"])
    assert API_KEY not in str(info.value)


def test_default_post_maps_socket_timeout(monkeypatch):
    import rag.embedding as embedding

    def urlopen(request, timeout):
        raise TimeoutError("timed out")

    monkeypatch.setattr(embedding.urllib.request, "urlopen", urlopen)

    with pytest.raises(EmbeddingError, match="timed out"):
        VoyageEmbedder(API_KEY).embed_documents(["a"])


def test_embed_query_sends_query_input_type():
    post = FakePost()

    vector = embedder(post, model="voyage-3.5-lite", timeout_s=7.0).embed_query("foreign-currency fee")

    assert len(post.calls) == 1
    call = post.calls[0]
    assert call["url"] == VOYAGE_EMBEDDINGS_URL
    assert call["headers"]["Authorization"] == f"Bearer {API_KEY}"
    assert call["body"] == {
        "input": ["foreign-currency fee"], "model": "voyage-3.5-lite", "input_type": "query", "output_dimension": 4,
    }
    assert call["timeout"] == 7.0
    assert vector == [0.0, 20.0, 0.0, 0.0]


def test_embed_query_documents_still_use_document_input_type():
    post = FakePost()
    e = embedder(post)

    e.embed_query("q")
    e.embed_documents(["d"])

    assert [c["body"]["input_type"] for c in post.calls] == ["query", "document"]


def expect_query_error(post, match: str) -> EmbeddingError:
    with pytest.raises(EmbeddingError, match=match) as info:
        embedder(post).embed_query("what is the fee?")
    assert API_KEY not in str(info.value)
    assert API_KEY not in repr(info.value)
    return info.value


def test_embed_query_timeout_raises():
    def post(url, headers, body, timeout):
        raise TimeoutError(f"timed out sending {headers['Authorization']}")

    expect_query_error(post, "timed out")


def test_embed_query_network_error_raises():
    def post(url, headers, body, timeout):
        raise urllib.error.URLError(f"connection refused for {headers['Authorization']}")

    expect_query_error(post, "request failed")


@pytest.mark.parametrize("status", [500, 502, 503])
def test_embed_query_http_5xx_raises(status: int):
    expect_query_error(lambda *a: (status, f'{{"detail": "bad key {API_KEY}"}}'.encode()), f"HTTP {status}")


@pytest.mark.parametrize("body", [b"not json", b"{}", b'{"data": [{"no_embedding": 1}]}'])
def test_embed_query_malformed_body_raises(body: bytes):
    expect_query_error(lambda *a: (200, body), "malformed")


def test_embed_query_wrong_dimension_raises():
    body = json.dumps({"data": [{"index": 0, "embedding": [0.0] * 3}]}).encode()

    expect_query_error(lambda *a: (200, body), "length 3, expected 4")
