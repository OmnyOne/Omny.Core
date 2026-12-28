CREATE TABLE omny_tenant_profiles (
    id TEXT PRIMARY KEY,
    type TEXT,
    subtype TEXT CHECK (subtype IS NULL OR type IS NOT NULL),
    time_zone TEXT
);
CREATE TABLE omny_tenant_domains (
    domain TEXT PRIMARY KEY CHECK (domain <> '' AND domain = lower(domain) AND right(domain, 1) <> '.'),
    tenant_id TEXT NOT NULL REFERENCES omny_tenant_profiles,
    owner_issuer TEXT NOT NULL CHECK (owner_issuer <> ''),
    owner_subject TEXT NOT NULL CHECK (owner_subject <> '')
);
CREATE TABLE omny_tenant_assignments (
    tenant_id TEXT NOT NULL,
    issuer TEXT NOT NULL,
    subject TEXT NOT NULL,
    PRIMARY KEY (tenant_id, issuer, subject)
);
CREATE TABLE omny_tenant_roles (
    tenant_id TEXT NOT NULL,
    issuer TEXT NOT NULL,
    subject TEXT NOT NULL,
    role TEXT NOT NULL,
    PRIMARY KEY (tenant_id, issuer, subject, role),
    FOREIGN KEY (tenant_id, issuer, subject) REFERENCES omny_tenant_assignments ON DELETE CASCADE
);

CREATE TABLE omny_role_permissions (
    tenant_id TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role <> 'admin'),
    permission TEXT NOT NULL,
    PRIMARY KEY (tenant_id, role, permission)
);
INSERT INTO omny_role_permissions VALUES ('sample', 'scheduler', 'courts.manage');

INSERT INTO omny_tenant_profiles (id) VALUES ('generic');
INSERT INTO omny_tenant_domains (domain, tenant_id, owner_issuer, owner_subject)
VALUES ('generic.example.test', 'generic', 'https://example.test', 'generic-owner');
