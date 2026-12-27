CREATE TABLE visits (
    tenant_id text NOT NULL,
    id text NOT NULL,
    name text NOT NULL,
    PRIMARY KEY (tenant_id, id)
);
CREATE INDEX visits_by_tenant_name ON visits (tenant_id, name);
