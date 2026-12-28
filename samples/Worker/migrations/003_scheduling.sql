CREATE TABLE scheduling_overrides (
    scope_key TEXT PRIMARY KEY NOT NULL,
    calendar TEXT NOT NULL CHECK (calendar IN ('all-year', 'seasonal')),
    slot_minutes BIGINT NOT NULL CHECK (slot_minutes BETWEEN 1 AND 1440),
    advance_days BIGINT NOT NULL CHECK (advance_days BETWEEN 0 AND 365)
);

INSERT INTO scheduling_overrides (scope_key, calendar, slot_minutes, advance_days)
VALUES ('tenant/sample-alternate', 'all-year', 75, 5);
