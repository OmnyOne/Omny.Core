-- Groups of a product's members. The product owns the members and anything else a group carries.
CREATE TABLE omny_groups (
    tenant_id TEXT NOT NULL,
    id UUID NOT NULL,
    name TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (tenant_id, id)
);

CREATE TABLE omny_group_members (
    tenant_id TEXT NOT NULL,
    id UUID NOT NULL,
    group_id UUID NOT NULL,
    member_id UUID NOT NULL,
    added_by UUID,
    added_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    removed_at TIMESTAMPTZ,
    PRIMARY KEY (tenant_id, id),
    FOREIGN KEY (tenant_id, group_id) REFERENCES omny_groups (tenant_id, id)
);

CREATE UNIQUE INDEX omny_group_members_current_idx
    ON omny_group_members (tenant_id, group_id, member_id) WHERE removed_at IS NULL;
