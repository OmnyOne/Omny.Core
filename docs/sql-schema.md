# SQL naming conventions

Use lowercase `snake_case` in migrations and SQL shared by C# and TypeScript. Use plural table names such as `omny_auth_sessions`, `omny_tenant_profiles`, and `visit_receipts`. Use singular column names such as `tenant_id`, `subject_id`, and `idle_expires_at`. Name foreign keys after the referenced entity and use `_at` for instants stored in UTC. Use lowercase ASCII identifiers that work unquoted in PostgreSQL and SQLite.

The checked-in migrations own the SQL names. SqlKata statements, explicit C# row mapping, and TypeScript queries all use those names directly. Application properties and JSON fields can use their language or API conventions. For example, PostgreSQL uses `oidc_issuer` and `subject_id`, and both auth implementations map those fields to the issuer and subject in their session model.

The existing `omny_outbox` and `omny_inbox` names are compatibility exceptions. Rename an existing table or column with a new migration and coordinated consumer rollout. Keep applied migration files immutable.

Consider a naming strategy when Omny generates schemas or mappings. Configure it once for a schema, with explicit overrides for existing tables and external databases. Generate or consume the same mapping in both languages so changing a naming policy cannot silently redirect queries. Questions include how to pluralize irregular nouns, reserve provider-specific names, and detect collisions and migrations when a policy changes.
