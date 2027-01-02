CREATE TABLE omny_payment_accounts (
    tenant_id TEXT PRIMARY KEY,
    provider TEXT NOT NULL,
    environment TEXT NOT NULL CHECK (environment IN ('sandbox', 'live')),
    currency TEXT NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    client_id TEXT NOT NULL,
    client_secret_protected TEXT NOT NULL,
    webhook_id TEXT NOT NULL DEFAULT '',
    enabled BOOLEAN NOT NULL,
    updated_by TEXT NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- merchant_id is '' for the platform's own account and the tenant ID for the tenant's account.
CREATE TABLE omny_payments (
    id UUID PRIMARY KEY,
    tenant_id TEXT NOT NULL,
    merchant_id TEXT NOT NULL CHECK (merchant_id = '' OR merchant_id = tenant_id),
    provider TEXT NOT NULL,
    environment TEXT NOT NULL CHECK (environment IN ('sandbox', 'live')),
    purpose TEXT NOT NULL,
    reference TEXT NOT NULL,
    payer_id TEXT NOT NULL,
    description TEXT NOT NULL,
    amount NUMERIC(12, 2) NOT NULL CHECK (amount > 0),
    currency TEXT NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    status TEXT NOT NULL CHECK (status IN
        ('pending', 'capturing', 'completed', 'failed', 'cancelled', 'refunded', 'reversed')),
    provider_order_id TEXT,
    provider_capture_id TEXT,
    issue TEXT,
    data TEXT,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    completed_at TIMESTAMPTZ,
    UNIQUE (merchant_id, provider, provider_order_id)
);

CREATE INDEX omny_payments_capture_idx ON omny_payments (tenant_id, provider_capture_id);
CREATE INDEX omny_payments_payer_idx ON omny_payments (tenant_id, merchant_id, payer_id, created_at DESC);
CREATE INDEX omny_payments_tenant_idx ON omny_payments (tenant_id, merchant_id, created_at DESC);

-- Only one payment for a purpose and reference may take money at a time.
CREATE TABLE omny_payment_claims (
    tenant_id TEXT NOT NULL,
    purpose TEXT NOT NULL,
    reference TEXT NOT NULL,
    payment_id UUID NOT NULL REFERENCES omny_payments (id) ON DELETE CASCADE,
    PRIMARY KEY (tenant_id, purpose, reference)
);

-- Provider notifications that have been applied.
CREATE TABLE omny_payment_events (
    merchant_id TEXT NOT NULL,
    provider TEXT NOT NULL,
    event_id TEXT NOT NULL,
    tenant_id TEXT NOT NULL,
    payment_id UUID REFERENCES omny_payments (id) ON DELETE CASCADE,
    event_type TEXT NOT NULL,
    amount NUMERIC(12, 2),
    received_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, merchant_id, provider, event_id)
);
