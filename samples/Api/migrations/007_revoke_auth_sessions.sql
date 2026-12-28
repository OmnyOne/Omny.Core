CREATE INDEX omny_auth_sessions_subject_scope
    ON omny_auth_sessions (tenant_id, domain_name, oidc_issuer, subject_id);

CREATE FUNCTION omny_revoke_auth_sessions(
    p_tenant TEXT, p_domain TEXT, p_issuer TEXT, p_subject TEXT
) RETURNS bigint LANGUAGE sql AS $$
    WITH revoked AS (
        DELETE FROM omny_auth_sessions
        WHERE tenant_id = p_tenant AND domain_name = p_domain
          AND oidc_issuer = p_issuer AND subject_id = p_subject
        RETURNING 1
    )
    SELECT COUNT(*) FROM revoked;
$$;
