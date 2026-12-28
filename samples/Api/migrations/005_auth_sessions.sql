CREATE TABLE omny_auth_sessions (
    token_hash TEXT PRIMARY KEY CHECK (token_hash ~ '^[0-9a-f]{64}$'),
    tenant_id TEXT NOT NULL,
    domain_name TEXT NOT NULL,
    oidc_issuer TEXT NOT NULL,
    subject_id TEXT NOT NULL,
    idle_expires_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX omny_auth_sessions_expiry ON omny_auth_sessions (expires_at);

CREATE FUNCTION omny_create_auth_session(
    p_hash TEXT, p_tenant TEXT, p_domain TEXT, p_issuer TEXT, p_subject TEXT
) RETURNS void LANGUAGE sql AS $$
    INSERT INTO omny_auth_sessions
        (token_hash, tenant_id, domain_name, oidc_issuer, subject_id, idle_expires_at, expires_at)
    VALUES (p_hash, p_tenant, p_domain, p_issuer, p_subject,
        statement_timestamp() + INTERVAL '30 minutes', statement_timestamp() + INTERVAL '8 hours');
$$;

CREATE FUNCTION omny_find_auth_session(p_hash TEXT, p_tenant TEXT, p_domain TEXT)
RETURNS TABLE(oidc_issuer TEXT, subject_id TEXT) LANGUAGE sql STABLE AS $$
    SELECT s.oidc_issuer, s.subject_id FROM omny_auth_sessions s
    WHERE s.token_hash = p_hash AND s.tenant_id = p_tenant AND s.domain_name = p_domain
      AND s.idle_expires_at > statement_timestamp() AND s.expires_at > statement_timestamp();
$$;

CREATE FUNCTION omny_refresh_auth_session(p_hash TEXT, p_next_hash TEXT, p_tenant TEXT, p_domain TEXT)
RETURNS boolean LANGUAGE sql AS $$
    WITH rotated AS (
        UPDATE omny_auth_sessions
        SET token_hash = p_next_hash, idle_expires_at = LEAST(expires_at, statement_timestamp() + INTERVAL '30 minutes')
        WHERE token_hash = p_hash AND tenant_id = p_tenant AND domain_name = p_domain
          AND idle_expires_at > statement_timestamp() AND expires_at > statement_timestamp()
        RETURNING token_hash
    )
    SELECT EXISTS (SELECT 1 FROM rotated);
$$;

CREATE FUNCTION omny_remove_auth_session(p_hash TEXT, p_tenant TEXT, p_domain TEXT)
RETURNS void LANGUAGE sql AS $$
    DELETE FROM omny_auth_sessions WHERE token_hash = p_hash AND tenant_id = p_tenant AND domain_name = p_domain;
$$;
