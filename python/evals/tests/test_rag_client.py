"""The RAG client against a local http.server on 127.0.0.1 (no external network)."""

import json
import socket
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pytest

from evals.rag_client import RagError, is_allowed_base_url, search

TOKEN = "t" * 40
QUERY = "What is the SECRET-QUERY fee?"
RESULT = {
    "rank": 1, "score": 0.03, "similarity": 0.71, "trust": "untrusted", "content": "...",
    "citation": {"document_id": "fees", "title": "Fees", "section": "Foreign-currency fee",
                 "source_path": "acme/fees.md", "chunk_index": 2},
}


class FakeRag:
    """Records each request; `respond(handler)` decides the answer (default: 200 with one result)."""

    def __init__(self):
        self.requests: list[dict] = []
        self.respond = lambda handler: handler.send_json(200, {"tenant_id": "acme", "results": [RESULT]})


@pytest.fixture
def rag():
    fake = FakeRag()

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            fake.requests.append({
                "path": self.path,
                "authorization": self.headers.get("Authorization"),
                "content_type": self.headers.get("Content-Type"),
                "body": json.loads(self.rfile.read(length)),
            })
            fake.respond(self)

        def send_json(self, status, payload, raw: bytes | None = None, headers=()):
            body = raw if raw is not None else json.dumps(payload).encode("utf-8")
            self.send_response(status)
            for name, value in headers:
                self.send_header(name, value)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    server.daemon_threads = True
    server.block_on_close = False
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
    thread.start()
    fake.url = f"http://127.0.0.1:{server.server_address[1]}"
    yield fake
    server.shutdown()
    server.server_close()
    thread.join(timeout=5)


def test_sends_tenant_query_top_k_and_bearer_token(rag):
    results = search(rag.url + "/", TOKEN, "acme", QUERY, 3)

    assert results == [RESULT]
    request = rag.requests[0]
    assert request["path"] == "/search"
    assert request["authorization"] == f"Bearer {TOKEN}"
    assert request["content_type"] == "application/json"
    assert request["body"] == {"tenant_id": "acme", "query": QUERY, "top_k": 3}


def test_keeps_a_base_path(rag):
    search(rag.url + "/rag", TOKEN, "acme", QUERY, 3)
    assert rag.requests[0]["path"] == "/rag/search"


@pytest.mark.parametrize("url", [
    "http://example.com", "http://10.0.0.5:8010", "ftp://127.0.0.1", "127.0.0.1:8010", "", "https://", "not a url",
])
def test_rejects_disallowed_url_before_any_request(url, monkeypatch):
    def no_network(*args, **kwargs):
        raise AssertionError("a request was made")

    monkeypatch.setattr(socket, "create_connection", no_network)
    with pytest.raises(ValueError):
        search(url, TOKEN, "acme", QUERY, 3)


@pytest.mark.parametrize("url, allowed", [
    ("https://rag.example.com", True), ("http://127.0.0.1:8010", True), ("http://localhost:8010", True),
    ("http://[::1]:8010", True), ("http://127.0.0.2", True), ("http://rag.example.com", False),
    ("https://user@", False), (None, False),
])
def test_allowed_base_urls(url, allowed):
    assert is_allowed_base_url(url) is allowed


def _assert_safe(error: RagError):
    assert TOKEN not in str(error) and "SECRET-QUERY" not in str(error)
    assert error.__cause__ is None or TOKEN not in str(error.__cause__)


@pytest.mark.parametrize("status", [401, 400, 500, 503, 204])
def test_non_200_status(rag, status):
    rag.respond = lambda handler: handler.send_json(status, {"error": "x", "echo": TOKEN}) if status != 204 \
        else handler.send_json(204, None, raw=b"")
    with pytest.raises(RagError, match=f"HTTP {status}") as error:
        search(rag.url, TOKEN, "acme", QUERY, 3)
    _assert_safe(error.value)


def test_does_not_follow_a_redirect(rag):
    rag.respond = lambda handler: handler.send_json(
        307, {}, headers=[("Location", rag.url + "/elsewhere")]) if handler.path == "/search" \
        else handler.send_json(200, {"results": []})
    with pytest.raises(RagError, match="HTTP 307") as error:
        search(rag.url, TOKEN, "acme", QUERY, 3)
    assert [request["path"] for request in rag.requests] == ["/search"]
    _assert_safe(error.value)


def test_timeout(rag):
    def slow(handler):
        time.sleep(1.0)
        try:
            handler.send_json(200, {"results": []})
        except OSError:
            pass  # the client gave up

    rag.respond = slow
    with pytest.raises(RagError, match="timeout") as error:
        search(rag.url, TOKEN, "acme", QUERY, 3, timeout=0.2)
    _assert_safe(error.value)


def test_connection_refused():
    probe = socket.socket()
    probe.bind(("127.0.0.1", 0))
    port = probe.getsockname()[1]
    probe.close()
    with pytest.raises(RagError, match="connection error") as error:
        search(f"http://127.0.0.1:{port}", TOKEN, "acme", QUERY, 3, timeout=10)
    _assert_safe(error.value)


@pytest.mark.parametrize("raw", [
    b"not json", b"[]", b'{"results": {}}', b'{"tenant_id": "acme"}', b'{"results": [1]}',
    b'{"results": [{"similarity": "high", "citation": {"document_id": "fees", "section": "x"}}]}',
    b'{"results": [{"similarity": 0.5}]}', b"\xff\xfe",
])
def test_malformed_body(rag, raw):
    rag.respond = lambda handler: handler.send_json(200, None, raw=raw)
    with pytest.raises(RagError, match="malformed response") as error:
        search(rag.url, TOKEN, "acme", QUERY, 3)
    _assert_safe(error.value)


def test_null_similarity_is_valid(rag):
    bm25_only = {**RESULT, "similarity": None}
    rag.respond = lambda handler: handler.send_json(200, {"results": [bm25_only]})
    assert search(rag.url, TOKEN, "acme", QUERY, 3) == [bm25_only]
