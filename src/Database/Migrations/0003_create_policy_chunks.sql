CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;
CREATE TABLE IF NOT EXISTS policy_chunks (
    tenant_id       text         NOT NULL,
    document_id     text         NOT NULL,
    chunk_index     integer      NOT NULL,
    title           text         NOT NULL,
    section         text         NOT NULL,
    source_path     text         NOT NULL,
    content         text         NOT NULL,
    embedding       public.vector(1024) NOT NULL,
    embedding_model text         NOT NULL,
    ingested_at     timestamptz  NOT NULL,
    PRIMARY KEY (tenant_id, document_id, chunk_index)
);
