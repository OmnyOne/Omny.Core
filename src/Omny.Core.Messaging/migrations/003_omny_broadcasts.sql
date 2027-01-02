-- What was sent, and to whom at the time. The audience is kept as data so that it can be worded in any language.
CREATE TABLE omny_broadcasts (
    tenant_id TEXT NOT NULL,
    id UUID NOT NULL,
    event_id UUID NOT NULL,
    sender_id UUID NOT NULL,
    sender_name TEXT NOT NULL,
    subject TEXT NOT NULL,
    body TEXT NOT NULL,
    everyone BOOLEAN NOT NULL,
    individual_count INTEGER NOT NULL,
    recipient_count INTEGER NOT NULL,
    status TEXT NOT NULL CHECK (status IN ('Queued', 'Captured', 'Sent', 'Failed')),
    queued_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (tenant_id, id),
    UNIQUE (tenant_id, event_id)
);

CREATE INDEX omny_broadcasts_history_idx ON omny_broadcasts (tenant_id, queued_at DESC);

-- The group's name is copied so that history still reads correctly after a rename.
CREATE TABLE omny_broadcast_groups (
    tenant_id TEXT NOT NULL,
    broadcast_id UUID NOT NULL,
    group_id UUID NOT NULL,
    group_name TEXT NOT NULL,
    position INTEGER NOT NULL,
    PRIMARY KEY (tenant_id, broadcast_id, group_id),
    FOREIGN KEY (tenant_id, broadcast_id) REFERENCES omny_broadcasts (tenant_id, id) ON DELETE CASCADE
);

CREATE TABLE omny_broadcast_recipients (
    tenant_id TEXT NOT NULL,
    broadcast_id UUID NOT NULL,
    member_id UUID NOT NULL,
    name TEXT NOT NULL,
    email TEXT NOT NULL,
    individual BOOLEAN NOT NULL,
    status TEXT NOT NULL CHECK (status IN ('Queued', 'Captured', 'Sent', 'Failed')),
    failure_reason TEXT,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (tenant_id, broadcast_id, member_id),
    FOREIGN KEY (tenant_id, broadcast_id) REFERENCES omny_broadcasts (tenant_id, id) ON DELETE CASCADE
);

CREATE INDEX omny_broadcast_recipients_name_idx ON omny_broadcast_recipients (tenant_id, broadcast_id, name);
CREATE INDEX omny_broadcast_recipients_status_idx ON omny_broadcast_recipients (tenant_id, broadcast_id, status);
