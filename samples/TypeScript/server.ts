import { randomUUID } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { configuredAuthorization } from "./authorization.ts";
import { resolveTenantHost } from "./origin-security.ts";
import { postgresSessions } from "./postgres-sessions.ts";
import { sessionRoutes } from "./session-routes.ts";
import { traceRequest } from "./tracing.ts";
import { createServer, request as httpRequest } from "node:http";
import { createApi, defineApi, event, tenantDatabase, tenantProfileClient, BrowserSessions, allowsSessionMutation, readSessionCookie } from "../../src/omny-typescript/index.ts";

const tenantApi = new URL(process.env.OMNY_TENANT_API ?? "http://localhost:5000");
const localCognito = process.env.OMNY_COGNITO_CONFIG_FILE && existsSync(process.env.OMNY_COGNITO_CONFIG_FILE)
    ? JSON.parse(readFileSync(process.env.OMNY_COGNITO_CONFIG_FILE, "utf8")) as { issuer: string; audience: string }
    : undefined;
const domains = tenantProfileClient((domain, signal) => backend("/api/tenant", domain, signal));

function backend(path: string, domain: string, signal: AbortSignal, authorization?: string, cookie?: string) {
    return new Promise<Response>((resolve, reject) => {
        const originSecret = process.env.OMNY_ORIGIN_SECRET;
        const outgoing = httpRequest(new URL(path, tenantApi), {
            headers: { host: domain, ...(originSecret ? {
                "x-omny-origin-secret": originSecret,
                "x-omny-tenant-domain": domain
            } : {}), ...(authorization ? { authorization } : {}), ...(cookie ? { cookie } : {}) },
            signal: AbortSignal.any([signal, AbortSignal.timeout(4_000)])
        }, incoming => {
            let body = "";
            incoming.setEncoding("utf8").on("data", chunk => { body += chunk; });
            incoming.on("error", reject);
            incoming.on("end", () => {
                const status = incoming.statusCode ?? 502;
                const headers = new Headers({ "cache-control": "no-store" });
                if (incoming.headers["www-authenticate"])
                    headers.set("www-authenticate", incoming.headers["www-authenticate"]);
                resolve(new Response(status === 204 ? null : body, { status, headers }));
            });
        });
        outgoing.on("error", reject).end();
    });
}
const checked = event<{ tenant: string }>("typescript.checked.v1");
checked.handle(({ tenant }) => console.info("Status requested for", tenant));
const auth = configuredAuthorization(localCognito, process.env.OMNY_TENANT_OIDC_JSON);
const sessionDatabaseUrl = process.env.OMNY_PLATFORM_DATABASE_URL ?? process.env.OMNY_DATABASE_URL;
const cookieRoutes = sessionDatabaseUrl
    ? sessionRoutes(new BrowserSessions(postgresSessions(sessionDatabaseUrl)), auth)
    : [];
const api = createApi(domains, [
    ...cookieRoutes,
    defineApi("GET", "/typescript/status", async ({ tenant }) => {
        const databaseConfigured = Boolean(await tenantDatabase(tenant, process.env));
        await checked.publish({ tenant: tenant.id });
        return Response.json({ tenant: tenant.id, databaseConfigured });
    }, { public: true }),
    defineApi("GET", "/typescript/session", ({ userId }) =>
        Response.json({ userId }, { headers: { "cache-control": "no-store" } })),
    defineApi("GET", "/api/sample/tenant", ({ tenant }) =>
        Response.json(tenant, { headers: { "cache-control": "no-store" } }), { public: true }),
    defineApi("GET", "/api/sample/courts", ({ request }) =>
        backend("/api/access/courts", new URL(request.url).hostname, request.signal,
            request.headers.get("authorization") ?? undefined, request.headers.get("cookie") ?? undefined), { public: true })
], auth);

createServer(async (request, response) => {
    const id = randomUUID();
    response.setHeader("X-Request-ID", id);
    try {
        if (request.url === "/health/ready") {
            response.writeHead(200).end();
            return;
        }
        const method = request.method ?? "GET";
        const headers = new Headers();
        for (let i = 0; i < request.rawHeaders.length; i += 2)
            headers.append(request.rawHeaders[i], request.rawHeaders[i + 1]);
        const host = resolveTenantHost(process.env.OMNY_ORIGIN_SECRET, headers, request.headers.host ?? "localhost");
        if (!host) {
            response.writeHead(403, { "cache-control": "no-store" }).end();
            return;
        }
        const origin = new URL(`http://${host}`);
        if (!localCognito || !["localhost", "127.0.0.1", "[::1]"].includes(origin.hostname))
            origin.protocol = "https:";
        const url = new URL(request.url ?? "/", origin);
        if (url.origin !== origin.origin) {
            response.writeHead(400).end();
            return;
        }
        headers.delete("x-omny-origin-secret");
        const input = new Request(url, { method, headers });
        if (!["GET", "HEAD", "OPTIONS"].includes(method) && readSessionCookie(headers.get("cookie")) &&
            !allowsSessionMutation(input, origin.origin)) {
            response.writeHead(403, { "cache-control": "no-store" }).end();
            return;
        }
        const result = await traceRequest(method, url.pathname, id, () => api(input));
        response.writeHead(result.status, Object.fromEntries(result.headers)).end(await result.text());
    } catch {
        response.writeHead(500).end();
    }
}).listen(Number(process.env.PORT ?? "3000"), "0.0.0.0");
