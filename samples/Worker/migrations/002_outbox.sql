CREATE TABLE omny_outbox (
    id text PRIMARY KEY,
    source_id text NOT NULL,
    body text NOT NULL,
    created_at text NOT NULL DEFAULT CURRENT_TIMESTAMP,
    sent_at text,
    last_attempt_at text,
    attempts integer NOT NULL DEFAULT 0,
    last_error text,
    dead_lettered_at text
);

CREATE TABLE visit_receipts (
    tenant_id text NOT NULL,
    visit_id text NOT NULL,
    source_id text NOT NULL,
    PRIMARY KEY (tenant_id, visit_id),
    FOREIGN KEY (tenant_id, visit_id) REFERENCES visits (tenant_id, id)
);
