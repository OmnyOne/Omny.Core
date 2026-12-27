import { randomUUID } from "node:crypto";
import { testAuthorization } from "./test-oidc.ts";
import { traceRequest } from "./tracing.ts";
import { createServer } from "node:http";
import { createApi, defineApi, event, tenantDatabase } from "../../src/omny-typescript/index.ts";

const domains = new Map([["localhost", { id: "sample" }], ["127.0.0.1", { id: "sample" }]]);
const checked = event<{ tenant: string }>("typescript.checked.v1");
checked.handle(({ tenant }) => console.info("Status requested for", tenant));
const api = createApi(domains, [
    defineApi("GET", "/typescript/status", async ({ tenant }) => {
        const databaseConfigured = Boolean(await tenantDatabase(tenant, process.env));
        await checked.publish({ tenant: tenant.id });
        return Response.json({ tenant: tenant.id, databaseConfigured });
    }, { public: true }),
    defineApi("GET", "/typescript/session", ({ userId }) => Response.json({ userId }))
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
}).listen(Number(process.env.PORT ?? "3000"), "127.0.0.1");
