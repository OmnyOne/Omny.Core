-- Only hosts that turn on RecordVerifiedEmails need this table.
CREATE TABLE omny_verified_emails (
    oidc_issuer TEXT NOT NULL,
    subject_id TEXT NOT NULL,
    email TEXT NOT NULL,
    verified_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (oidc_issuer, subject_id)
);
