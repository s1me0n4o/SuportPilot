ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answer text NULL;
ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answered_at timestamptz NULL;
