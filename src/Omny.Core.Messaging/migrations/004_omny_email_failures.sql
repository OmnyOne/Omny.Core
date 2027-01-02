-- Every email that did not reach its recipient, whatever it was sent for.
CREATE TABLE omny_email_failures (
    tenant_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    reference_id UUID NOT NULL,
    member_id UUID NOT NULL,
    failure_type TEXT NOT NULL CHECK (failure_type IN ('Refused', 'GaveUp', 'Bounced', 'Complained', 'Rejected')),
    recipient TEXT NOT NULL,
    subject TEXT NOT NULL,
    reason TEXT NOT NULL,
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (tenant_id, kind, reference_id, member_id, failure_type)
);

CREATE INDEX omny_email_failures_history_idx ON omny_email_failures (tenant_id, occurred_at DESC);
