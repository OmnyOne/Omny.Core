import {
    allowsSessionMutation, defineApi, readSessionCookie, sessionCookie, sessionScope,
    type ApiContext, type BrowserSessions, type TenantAuthorization
} from "../../src/omny-typescript/index.ts";

export function sessionRoutes(sessions: BrowserSessions, auth: TenantAuthorization) {
    const scope = ({ request, tenant }: ApiContext) => sessionScope(tenant.id, new URL(request.url).hostname);
    const cookie = (request: Request) => readSessionCookie(request.headers.get("cookie"));
    const allowed = (request: Request) => allowsSessionMutation(request, new URL(request.url).origin);
    const response = (status: number, value?: string | null) => new Response(null, {
        status,
        headers: { "cache-control": "no-store", ...(value !== undefined ? { "set-cookie": sessionCookie(value) } : {}) }
    });

    auth.session = async (request, tenant) => {
        const token = cookie(request);
        if (!token) return undefined;
        const record = await sessions.find(scope({ request, tenant }), token);
        const configuration = await auth.oidc(tenant);
        return configuration && record?.issuer === configuration.issuer ? record.subject : undefined;
    };

    const path = "/api/sample/session";
    return [
        defineApi("GET", path, ({ userId }) =>
            Response.json({ userId }, { headers: { "cache-control": "no-store" } })),
        defineApi("POST", path, async context => {
            const { request, tenant } = context;
            if (!allowed(request)) return response(403);
            const bearer = /^Bearer (\S+)$/i.exec(request.headers.get("authorization") ?? "")?.[1];
            const configuration = await auth.oidc(tenant);
            const user = bearer && configuration ? await auth.verifyBearer(bearer, configuration) : false;
            if (typeof user !== "string" || !configuration) return response(401);

            const old = cookie(request);
            if (old) await sessions.remove(scope(context), old);
            return response(204, await sessions.create(scope(context), { issuer: configuration.issuer, subject: user }));
        }, { public: true }),
        defineApi("POST", path + "/refresh", async context => {
            const { request, tenant } = context;
            if (!allowed(request)) return response(403);
            const token = cookie(request);
            if (!token || !await auth.session?.(request, tenant)) return response(401);
            const rotated = await sessions.rotate(scope(context), token);
            return rotated ? response(204, rotated) : response(401);
        }, { public: true }),
        defineApi("DELETE", path, async context => {
            const { request } = context;
            if (!allowed(request)) return response(403);
            const token = cookie(request);
            if (token) await sessions.remove(scope(context), token);
            return response(204, null);
        }, { public: true }),
        defineApi("DELETE", path + "s", async context => {
            const { request, tenant } = context;
            if (!allowed(request)) return response(403);
            const token = cookie(request);
            const record = token ? await sessions.find(scope(context), token) : undefined;
            const configuration = await auth.oidc(tenant);
            if (!record || !configuration || record.issuer !== configuration.issuer) return response(401);
            await sessions.revoke(scope(context), record);
            return response(204, null);
        }, { public: true })
    ];
}
