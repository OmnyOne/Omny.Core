import { createRemoteJWKSet, jwtVerify } from "jose";
import type { TenantAuthorization } from "../../src/omny-typescript/index.ts";

export function testAuthorization(issuer: string | undefined): TenantAuthorization | undefined {
    if (!issuer) return undefined;
    const local = new URL(issuer);
    if (local.protocol !== "http:" || local.hostname !== "localhost")
        throw new Error("The test OIDC issuer must be localhost.");
    let keys: ReturnType<typeof createRemoteJWKSet> | undefined;
    return {
        oidc: () => ({ issuer, audience: "omny-api" }),
        async verifyBearer(token, oidc) {
            try {
                if (!keys) {
                    const response = await fetch(new URL("/.well-known/openid-configuration", local), {
                        redirect: "error", signal: AbortSignal.timeout(2_000)
                    });
                    if (!response.ok) return false;
                    const discovery = await response.json();
                    const jwks = new URL(discovery.jwks_uri);
                    if (discovery.issuer !== issuer || jwks.origin !== local.origin) return false;
                    keys = createRemoteJWKSet(jwks);
                }
                const { payload } = await jwtVerify(token, keys, {
                    issuer: oidc.issuer, audience: oidc.audience, requiredClaims: ["sub", "exp"]
                });
                return payload.sub ?? false;
            } catch {
                return false;
            }
        }
    };
}
