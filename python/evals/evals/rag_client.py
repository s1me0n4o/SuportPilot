"""A minimal client for the RAG service's `POST /search` (standard library only).

Error messages hold the HTTP status or the failure kind only, never the token or the query. Redirects are not
followed and no proxy is used, so the bearer token only ever goes to the configured host.
"""

from __future__ import annotations

import ipaddress
import json
import socket
import urllib.error
import urllib.request
from typing import Any
from urllib.parse import urlsplit

MAX_RESPONSE_BYTES = 4 * 1024 * 1024


class RagError(Exception):
    """A failed search: a non-200 status, a timeout, a transport error or a malformed body."""


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401 - urllib hook
        return None  # urllib then raises HTTPError with the 3xx status


_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}), _NoRedirect())


def is_allowed_base_url(base_url: str | None) -> bool:
    """`https` with a host, or `http` to a loopback host (the rule of RetrievalOptions.IsAllowedBaseUrl)."""
    if not isinstance(base_url, str) or not base_url.strip():
        return False
    try:
        parts = urlsplit(base_url.strip())
        host = parts.hostname
    except ValueError:
        return False
    if not host:
        return False
    if parts.scheme == "https":
        return True
    return parts.scheme == "http" and _is_loopback(host)


def _is_loopback(host: str) -> bool:
    if host.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def search(base_url: str, token: str, tenant_id: str, query: str, top_k: int, timeout: float = 10.0) -> list[dict]:
    """The `results` list of one search. Raises ValueError for a disallowed URL (before any request), RagError for a
    failed request."""
    if not is_allowed_base_url(base_url):
        raise ValueError("the RAG URL must be https, or http to a loopback host")
    url = base_url.strip().rstrip("/") + "/search"
    body = json.dumps({"tenant_id": tenant_id, "query": query, "top_k": top_k}).encode("utf-8")
    request = urllib.request.Request(
        url, data=body, method="POST",
        headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json", "Accept": "application/json"},
    )
    try:
        with _OPENER.open(request, timeout=timeout) as response:
            status = response.status
            raw = response.read(MAX_RESPONSE_BYTES + 1)
    except urllib.error.HTTPError as error:
        error.close()
        raise RagError(f"search failed: HTTP {error.code}") from None
    except urllib.error.URLError as error:
        kind = "timeout" if isinstance(error.reason, (TimeoutError, socket.timeout)) else "connection error"
        raise RagError(f"search failed: {kind}") from None
    except (TimeoutError, socket.timeout):
        raise RagError("search failed: timeout") from None
    except OSError:
        raise RagError("search failed: connection error") from None

    if status != 200:
        raise RagError(f"search failed: HTTP {status}")
    if len(raw) > MAX_RESPONSE_BYTES:
        raise RagError("search failed: response too large")
    try:
        payload = json.loads(raw)
    except (ValueError, UnicodeDecodeError):
        raise RagError("search failed: malformed response") from None
    if not isinstance(payload, dict) or not isinstance(payload.get("results"), list):
        raise RagError("search failed: malformed response")
    results = payload["results"]
    if not all(_valid_result(result) for result in results):
        raise RagError("search failed: malformed response")
    return results


def _valid_result(result: Any) -> bool:
    if not isinstance(result, dict):
        return False
    similarity = result.get("similarity")
    if similarity is not None and (isinstance(similarity, bool) or not isinstance(similarity, (int, float))):
        return False
    citation = result.get("citation")
    return (
        isinstance(citation, dict)
        and isinstance(citation.get("document_id"), str)
        and isinstance(citation.get("section"), str)
    )
