import { createRemoteJWKSet, jwtVerify } from "jose";
import type { Oidc, TenantAuthorization } from "../../src/omny-typescript/index.ts";

export function configuredAuthorization(localCognito: Oidc | undefined,
    configuration: string | undefined): TenantAuthorization {
    const tenants = new Map<string, Oidc>(Object.entries(JSON.parse(configuration ?? "{}")));
    const keys = new Map<string, ReturnType<typeof createRemoteJWKSet>>();
    return {
        oidc(tenant) {
            return localCognito && ["sample", "sample-alternate", "all-year"].includes(tenant.id)
                ? localCognito
                : tenants.get(tenant.id);
        },
        async verifyBearer(token, oidc) {
            try {
                const issuer = new URL(oidc.issuer);
                if (issuer.protocol !== "https:" &&
                    !(oidc.issuer === localCognito?.issuer && issuer.protocol === "http:"
                        && ["localhost", "127.0.0.1"].includes(issuer.hostname)))
                    return false;

                let jwks = keys.get(oidc.issuer);
                if (!jwks) {
                    const discoveryUrl = oidc.issuer.replace(/\/$/, "") + "/.well-known/openid-configuration";
                    const response = await fetch(discoveryUrl, { redirect: "error", signal: AbortSignal.timeout(2_000) });
                    if (!response.ok) return false;
                    const discovery = await response.json();
                    const uri = new URL(discovery.jwks_uri);
                    if (discovery.issuer !== oidc.issuer || uri.origin !== issuer.origin) return false;
                    jwks = createRemoteJWKSet(uri);
                    keys.set(oidc.issuer, jwks);
                }
                const { payload } = await jwtVerify(token, jwks, {
                    issuer: oidc.issuer, requiredClaims: ["sub", "exp"]
                });
                const audienceMatches = payload.token_use !== undefined
                    ? payload.token_use === "access" && payload.client_id === oidc.audience
                    : payload.aud === oidc.audience || Array.isArray(payload.aud) && payload.aud.includes(oidc.audience);
                return audienceMatches ? payload.sub || false : false;
            } catch {
                return false;
            }
        }
    };
}
