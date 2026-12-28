import { Pool } from "pg";
import type { BrowserSessionStore } from "../../src/omny-typescript/index.ts";

export function postgresSessions(connectionString: string): BrowserSessionStore {
    const pool = new Pool({ connectionString });
    return {
        async create({ tenantId, domain }, hash, { issuer, subject }) {
            await pool.query("SELECT omny_create_auth_session($1, $2, $3, $4, $5)", [hash, tenantId, domain, issuer, subject]);
        },
        async find({ tenantId, domain }, hash) {
            const { rows } = await pool.query(
                "SELECT oidc_issuer, subject_id FROM omny_find_auth_session($1, $2, $3)", [hash, tenantId, domain]);
            return rows[0] && { issuer: rows[0].oidc_issuer, subject: rows[0].subject_id };
        },
        async rotate({ tenantId, domain }, hash, nextHash) {
            const { rows } = await pool.query(
                "SELECT omny_refresh_auth_session($1, $2, $3, $4) AS rotated", [hash, nextHash, tenantId, domain]);
            return rows[0]?.rotated === true;
        },
        async remove({ tenantId, domain }, hash) {
            await pool.query("SELECT omny_remove_auth_session($1, $2, $3)", [hash, tenantId, domain]);
        },
        async revoke({ tenantId, domain }, { issuer, subject }) {
            const { rows } = await pool.query(
                "SELECT omny_revoke_auth_sessions($1, $2, $3, $4) AS revoked", [tenantId, domain, issuer, subject]);
            return Number(rows[0]?.revoked ?? 0);
        }
    };
}
