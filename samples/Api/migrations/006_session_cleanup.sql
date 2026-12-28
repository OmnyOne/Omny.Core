CREATE INDEX omny_auth_sessions_idle_expiry ON omny_auth_sessions (idle_expires_at);

CREATE FUNCTION omny_cleanup_auth_sessions(p_limit integer)
RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE
    removed bigint;
BEGIN
    IF p_limit IS NULL OR p_limit < 1 OR p_limit > 10000 THEN
        RAISE EXCEPTION 'Session cleanup limit must be between 1 and 10000';
    END IF;
    WITH expired AS (
        SELECT token_hash FROM omny_auth_sessions
        WHERE idle_expires_at <= statement_timestamp() OR expires_at <= statement_timestamp()
        ORDER BY LEAST(idle_expires_at, expires_at), token_hash
        LIMIT p_limit
        FOR UPDATE SKIP LOCKED
    )
    DELETE FROM omny_auth_sessions s USING expired WHERE s.token_hash = expired.token_hash;
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;
