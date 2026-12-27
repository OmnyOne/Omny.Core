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
    }, { public: true })
]);

createServer(async (request, response) => {
    try {
        if (request.url === "/health/ready") {
            response.writeHead(200).end();
            return;
        }
        const url = new URL(request.url ?? "/", `http://${request.headers.host ?? "localhost"}`);
        const result = await api(new Request(url, { method: request.method }));
        response.writeHead(result.status, Object.fromEntries(result.headers)).end(await result.text());
    } catch {
        response.writeHead(500).end();
    }
}).listen(Number(process.env.PORT ?? "3000"), "127.0.0.1");
