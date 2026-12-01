import subprocess
import sys
from pathlib import Path

import pytest
from fastapi import FastAPI

from rag.api import main

PACKAGE_ROOT = Path(__file__).resolve().parents[1]
API_KEY = "pa-main-secret-key-321"
DB_PASSWORD = "main-db-pass-secret"
DSN = f"postgresql://supportpilot:{DB_PASSWORD}@localhost:5432/supportpilot"
TOKEN = "s" * 32
ENV = {"RAG_DATABASE_URL": DSN, "VOYAGE_API_KEY": API_KEY, "RAG_SERVICE_TOKEN": TOKEN}


class Recorder:
    def __init__(self):
        self.runs: list[tuple] = []
        self.searchers: list[tuple[str, str]] = []

    def run(self, app, **kwargs):
        self.runs.append((app, kwargs))

    def make_searcher(self, dsn, api_key):
        self.searchers.append((dsn, api_key))
        return object()


def start(argv=(), env=ENV):
    recorder = Recorder()
    code = main(list(argv), env, run=recorder.run, make_searcher=recorder.make_searcher)
    return code, recorder


def assert_no_secrets(capsys):
    captured = capsys.readouterr()
    for secret in (API_KEY, DB_PASSWORD, DSN, TOKEN):
        assert secret not in captured.out + captured.err
    return captured


def test_valid_environment_runs_on_localhost_default_port():
    code, recorder = start()

    assert code == 0
    [(app, kwargs)] = recorder.runs
    assert isinstance(app, FastAPI)
    assert kwargs == {"host": "127.0.0.1", "port": 8010}
    assert recorder.searchers == [(DSN, API_KEY)]


def test_host_and_port_arguments():
    code, recorder = start(["--host", "0.0.0.0", "--port", "9000"])

    assert code == 0
    assert recorder.runs[0][1] == {"host": "0.0.0.0", "port": 9000}


@pytest.mark.parametrize("missing", ["RAG_DATABASE_URL", "VOYAGE_API_KEY", "RAG_SERVICE_TOKEN"])
@pytest.mark.parametrize("blank", [None, "", "   "])
def test_missing_variable_returns_2_and_names_it(missing, blank, capsys):
    env = dict(ENV)
    if blank is None:
        del env[missing]
    else:
        env[missing] = blank

    code, recorder = start(env=env)

    assert code == 2
    assert recorder.runs == [] and recorder.searchers == []
    captured = assert_no_secrets(capsys)
    assert missing in captured.err
    assert all(name not in captured.err for name in ENV if name != missing)


def test_all_variables_missing_names_all(capsys):
    code, _ = start(env={})

    assert code == 2
    err = capsys.readouterr().err
    assert all(name in err for name in ENV)


def test_short_token_returns_2_without_its_value(capsys):
    short = "short-token-31-characters-long!"
    assert len(short) == 31

    code, recorder = start(env={**ENV, "RAG_SERVICE_TOKEN": short})

    assert code == 2
    assert recorder.runs == []
    captured = assert_no_secrets(capsys)
    assert "RAG_SERVICE_TOKEN" in captured.err
    assert short not in captured.err


def test_bad_arguments_return_2():
    code, recorder = start(["--port", "not-a-number"])

    assert code == 2
    assert recorder.runs == []


def test_default_searcher_uses_a_5s_statement_timeout(monkeypatch):
    import rag.api
    import rag.store

    calls = []
    monkeypatch.setattr(rag.store, "connect_postgres", lambda dsn, **kwargs: calls.append((dsn, kwargs)) or "conn")

    searcher = rag.api._default_searcher(DSN, API_KEY)
    connection = searcher._store._connect()

    assert connection == "conn"
    assert calls == [(DSN, {"statement_timeout_ms": 5000})]
    assert searcher._embedder.model == "voyage-3.5"


def test_importing_rag_api_does_not_import_uvicorn_or_psycopg():
    code = "import sys, rag.api; print('uvicorn' in sys.modules, 'psycopg' in sys.modules)"
    result = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, cwd=PACKAGE_ROOT, check=True)

    assert result.stdout.strip() == "False False"
