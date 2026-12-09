-- The ticket outbox: published_at is NULL until the broker confirmed the TicketSubmitted message. The Gateway's
-- TicketOutboxRelayService publishes every Pending ticket that is still NULL.
ALTER TABLE tickets ADD COLUMN IF NOT EXISTS published_at timestamptz NULL;
-- Tickets stored before the outbox were published at submit time or answered 503: mark them published so the relay
-- does not resend every historical ticket (see README for republishing one by hand).
UPDATE tickets SET published_at = created_at WHERE published_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_tickets_unpublished ON tickets (created_at, id) WHERE published_at IS NULL;
