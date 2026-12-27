CREATE TABLE omny_outbox (
    id uuid PRIMARY KEY,
    source_id text NOT NULL,
    body text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    last_attempt_at timestamptz,
    sent_at timestamptz,
    attempts integer NOT NULL DEFAULT 0
);
CREATE INDEX omny_outbox_pending ON omny_outbox (last_attempt_at, created_at) WHERE sent_at IS NULL;
CREATE INDEX omny_outbox_pending_source ON omny_outbox (source_id) WHERE sent_at IS NULL;

CREATE TABLE omny_inbox (
    consumer text NOT NULL,
    event_id uuid NOT NULL,
    received_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (consumer, event_id)
);

CREATE TABLE visit_receipts (
    tenant_id text NOT NULL,
    visit_id text NOT NULL,
    source_id text NOT NULL,
    PRIMARY KEY (tenant_id, visit_id),
    FOREIGN KEY (tenant_id, visit_id) REFERENCES visits (tenant_id, id)
);
