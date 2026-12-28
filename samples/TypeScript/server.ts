import { randomUUID } from "node:crypto";
import { testAuthorization } from "./test-oidc.ts";
import { traceRequest } from "./tracing.ts";
import { createServer, request as httpRequest } from "node:http";
import { createApi, defineApi, event, tenantDatabase, tenantProfileClient } from "../../src/omny-typescript/index.ts";

const tenantApi = new URL(process.env.OMNY_TENANT_API ?? "http://localhost:5000");
const domains = tenantProfileClient((domain, signal) => backend("/api/tenant", domain, signal));

function backend(path: string, domain: string, signal: AbortSignal, authorization?: string) {
    return new Promise<Response>((resolve, reject) => {
        const outgoing = httpRequest(new URL(path, tenantApi), {
            headers: { host: domain, ...(authorization ? { authorization } : {}) },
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
const api = createApi(domains, [
    defineApi("GET", "/typescript/status", async ({ tenant }) => {
        const databaseConfigured = Boolean(await tenantDatabase(tenant, process.env));
        await checked.publish({ tenant: tenant.id });
        return Response.json({ tenant: tenant.id, databaseConfigured });
    }, { public: true }),
    defineApi("GET", "/typescript/session", ({ userId }) => Response.json({ userId })),
    defineApi("GET", "/api/sample/tenant", ({ tenant }) =>
        Response.json(tenant, { headers: { "cache-control": "no-store" } }), { public: true }),
    defineApi("GET", "/api/sample/courts", ({ request }) =>
        backend("/api/access/courts", new URL(request.url).hostname, request.signal,
            request.headers.get("authorization") ?? undefined), { public: true })
], testAuthorization(process.env.OMNY_TEST_OIDC_ISSUER));

createServer(async (request, response) => {
    const id = randomUUID();
    response.setHeader("X-Request-ID", id);
    try {
        if (request.url === "/health/ready") {
            response.writeHead(200).end();
            return;
        }
        const url = new URL(request.url ?? "/", `http://${request.headers.host ?? "localhost"}`);
        const method = request.method ?? "GET";
        const headers = new Headers();
        for (let i = 0; i < request.rawHeaders.length; i += 2)
            headers.append(request.rawHeaders[i], request.rawHeaders[i + 1]);
        const result = await traceRequest(method, url.pathname, id,
            () => api(new Request(url, { method, headers })));
        response.writeHead(result.status, Object.fromEntries(result.headers)).end(await result.text());
    } catch {
        response.writeHead(500).end();
    }
}).listen(Number(process.env.PORT ?? "3000"), "0.0.0.0");
