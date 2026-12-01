from pathlib import Path

import pytest

from rag.corpus import CorpusError
from rag.embedding import EmbeddingError
from rag.ingest import main
from support import FakeEmbedder, FakeStore, write_doc

API_KEY = "pa-cli-secret-key-456"
DB_PASSWORD = "s3cr3t-db-pass"
DSN = f"postgresql://supportpilot:{DB_PASSWORD}@localhost:5432/supportpilot"
ENV = {"RAG_DATABASE_URL": DSN, "VOYAGE_API_KEY": API_KEY}


class Factories:
    def __init__(self, embedder=None, store=None):
        self.embedder = embedder or FakeEmbedder()
        self.store = store or FakeStore()
        self.api_keys: list[str] = []
        self.dsns: list[str] = []

    def make_embedder(self, api_key):
        self.api_keys.append(api_key)
        return self.embedder

    def make_store(self, dsn):
        self.dsns.append(dsn)
        return self.store


def run(argv, env=ENV, factories=None):
    factories = factories or Factories()
    code = main(argv, env, make_embedder=factories.make_embedder, make_store=factories.make_store)
    return code, factories


def assert_no_secrets(capsys):
    captured = capsys.readouterr()
    for secret in (API_KEY, DB_PASSWORD):
        assert secret not in captured.out
        assert secret not in captured.err
    return captured


def test_ingests_all_tenants(corpus: Path, capsys):
    code, f = run(["--policies", str(corpus)])

    out = assert_no_secrets(capsys).out
    assert code == 0
    assert f.store.calls == ["acme", "globex"]
    assert f.api_keys == [API_KEY]
    assert f.dsns == [DSN]
    assert out.splitlines() == ["acme: 2 documents, 4 chunks", "globex: 1 documents, 1 chunks"]


def test_ingests_one_tenant(corpus: Path, capsys):
    code, f = run(["--policies", str(corpus), "--tenant", "globex"])

    assert code == 0
    assert f.store.calls == ["globex"]
    assert assert_no_secrets(capsys).out.splitlines() == ["globex: 1 documents, 1 chunks"]


@pytest.mark.parametrize("missing", ["RAG_DATABASE_URL", "VOYAGE_API_KEY"])
@pytest.mark.parametrize("value", [None, "", "  "])
def test_missing_env_var_is_a_usage_error(corpus: Path, capsys, missing, value):
    env = dict(ENV)
    if value is None:
        del env[missing]
    else:
        env[missing] = value

    code, f = run(["--policies", str(corpus)], env=env)

    err = assert_no_secrets(capsys).err
    assert code == 2
    assert missing in err
    assert f.store.calls == []


def test_missing_policies_folder_is_a_usage_error(tmp_path: Path, capsys):
    code, f = run(["--policies", str(tmp_path / "nope")])

    assert code == 2
    assert "does not exist" in assert_no_secrets(capsys).err
    assert f.store.calls == []


@pytest.mark.parametrize("argv", [[], ["--tenant", "acme"], ["--policies"], ["--policies", "x", "--bogus"]])
def test_bad_arguments_are_a_usage_error(argv, capsys):
    code, f = run(argv)

    assert code == 2
    assert f.store.calls == []


def test_unknown_tenant_is_an_ingestion_failure(corpus: Path, capsys):
    code, f = run(["--policies", str(corpus), "--tenant", "initech"])

    assert code == 1
    assert "initech" in assert_no_secrets(capsys).err
    assert f.store.calls == []


def test_corpus_error_is_an_ingestion_failure(corpus: Path, capsys):
    write_doc(corpus, "acme", "broken.md", "no title\n")

    code, f = run(["--policies", str(corpus)])

    err = assert_no_secrets(capsys).err
    assert code == 1
    assert "acme/broken.md" in err
    assert "acme" not in f.store.calls


def test_empty_policies_folder_is_an_ingestion_failure(tmp_path: Path, capsys):
    code, f = run(["--policies", str(tmp_path)])

    assert code == 1
    assert "no tenant" in assert_no_secrets(capsys).err


def test_embedding_failure_is_reported_without_the_api_key(corpus: Path, capsys):
    factories = Factories(embedder=FakeEmbedder(fail=EmbeddingError(f"boom with {API_KEY}")))

    code, f = run(["--policies", str(corpus)], factories=factories)

    err = assert_no_secrets(capsys).err
    assert code == 1
    assert "EmbeddingError" in err
    assert "***" in err
    assert f.store.calls == []


@pytest.mark.parametrize(
    "dsn,password",
    [
        (DSN, DB_PASSWORD),
        (f"host=localhost dbname=supportpilot user=supportpilot password={DB_PASSWORD}", DB_PASSWORD),
        ("postgresql://u:p%40ss%2Fword@localhost/db", "p@ss/word"),
    ],
)
def test_database_failure_is_reported_without_the_dsn_password(corpus: Path, capsys, dsn, password):
    store = FakeStore(fail=RuntimeError(f"connection to {dsn} failed for password {password}"))

    code, _ = run(["--policies", str(corpus)], env={**ENV, "RAG_DATABASE_URL": dsn}, factories=Factories(store=store))

    err = capsys.readouterr().err
    assert code == 1
    assert password not in err
    assert "tenant 'acme'" in err


def test_store_factory_failure_is_an_ingestion_failure(corpus: Path, capsys):
    class Failing(Factories):
        def make_store(self, dsn):
            raise ModuleNotFoundError("No module named 'psycopg'")

    code, _ = run(["--policies", str(corpus)], factories=Failing())

    assert code == 1
    assert "psycopg" in assert_no_secrets(capsys).err


def test_stops_at_the_first_failing_tenant(corpus: Path, capsys):
    write_doc(corpus, "acme", "broken.md", "no title\n")

    code, f = run(["--policies", str(corpus)])

    assert code == 1
    assert f.store.calls == []
    assert assert_no_secrets(capsys).out == ""


def test_corpus_error_type_is_named(corpus: Path, capsys):
    code, _ = run(["--policies", str(corpus), "--tenant", "Bad"])

    assert code == 1
    assert CorpusError.__name__ in capsys.readouterr().err
