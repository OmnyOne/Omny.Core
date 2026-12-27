import { Provider } from "oidc-provider";

const issuer = new URL(process.env.OMNY_TEST_OIDC_ISSUER);
if (issuer.protocol !== "http:" || issuer.hostname !== "localhost") {
    throw new Error("The test issuer must be a localhost HTTP URL.");
}
const users = new Map([["alice", "Alice Sample"], ["bob", "Bob Sample"]]);
const provider = new Provider(issuer.href.replace(/\/$/, ""), {
    clients: [{
        client_id: "omny-playwright",
        application_type: "native",
        token_endpoint_auth_method: "none",
        grant_types: ["authorization_code"],
        redirect_uris: ["http://127.0.0.1/auth/test-callback"]
    }],
    pkce: { required: () => true },
    claims: { openid: ["sub"], profile: ["name"] },
    features: {
        devInteractions: { enabled: true },
        resourceIndicators: {
            enabled: true,
            defaultResource: () => "urn:omny:sample",
            getResourceServerInfo: (_context, resource) => {
                if (resource !== "urn:omny:sample") throw new Error("Unknown resource.");
                return { scope: "openid profile", audience: "omny-api", accessTokenFormat: "jwt", accessTokenTTL: 300 };
            }
        }
    },
    async findAccount(_context, accountId) {
        const name = users.get(accountId);
        if (name) return { accountId, async claims() { return { sub: accountId, name }; } };
    }
});
provider.listen(Number(process.env.PORT), "127.0.0.1");
