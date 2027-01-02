import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { extname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { createFormsHandler } from "../../../src/omny-forms/server.ts";
import { createProgram, forms, listPrograms } from "./programs.ts";
import type { Session } from "./programs.ts";

const tenantId = "sample";
// This sample has no sign-in, so everyone is a manager. A real host must check the caller's permission here.
const handleForms = createFormsHandler({ service: forms, tenant: () => tenantId, authorize: () => true });

async function handle(request: Request): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname === "/health") return new Response("ready");
    if (url.pathname === "/api/programs" && request.method === "GET") return Response.json(listPrograms());
    if (url.pathname === "/api/programs" && request.method === "POST") {
        const input = readProgram(await request.text());
        return input ? Response.json(await createProgram(tenantId, input.name, input.sessions), { status: 201 })
            : new Response("Enter a name and at least one complete session.", { status: 400 });
    }
    return await handleForms(request) ?? (url.pathname.startsWith("/api/") ? new Response(null, { status: 404 }) : page(url.pathname));
}

function readProgram(body: string): { name: string; sessions: Session[] } | undefined {
    const text = (value: unknown) => typeof value === "string" ? value.trim() : "";
    try {
        const input = JSON.parse(body);
        const sessions: Session[] = input.sessions.map((item: Record<string, unknown>) =>
            ({ ageGroup: text(item.ageGroup), location: text(item.location), time: text(item.time) }));
        const complete = sessions.length > 0 && sessions.every(item => item.ageGroup && item.location && item.time);
        return text(input.name) && complete ? { name: text(input.name), sessions } : undefined;
    } catch {
        return undefined;
    }
}

const site = resolve(process.env.OMNY_SITE ?? fileURLToPath(new URL("../React/dist", import.meta.url)));
const stylesheet = fileURLToPath(new URL("../site.css", import.meta.url));
const types: Record<string, string> = {
    ".html": "text/html; charset=utf-8", ".css": "text/css", ".js": "text/javascript", ".mjs": "text/javascript",
    ".json": "application/json", ".wasm": "application/wasm"
};

async function page(path: string): Promise<Response> {
    const file = path === "/site.css" ? stylesheet : join(site, decodeURIComponent(path));
    if (file !== stylesheet && !file.startsWith(site + sep)) return new Response(null, { status: 404 });
    const asset = extname(file) ? file : join(site, "index.html");
    try {
        return new Response(await readFile(asset), {
            headers: { "content-type": types[extname(asset)] ?? "application/octet-stream", "cache-control": "no-cache" }
        });
    } catch {
        return new Response(null, { status: 404 });
    }
}

createServer(async (incoming, outgoing) => {
    try {
        const chunks: Buffer[] = [];
        let size = 0;
        for await (const chunk of incoming) {
            size += chunk.length;
            if (size > 1_000_000) {
                outgoing.writeHead(413).end();
                return;
            }
            chunks.push(chunk);
        }
        const method = incoming.method ?? "GET";
        const response = await handle(new Request(new URL(incoming.url ?? "/", "http://localhost"), {
            method, body: ["GET", "HEAD"].includes(method) ? undefined : Buffer.concat(chunks)
        }));
        outgoing.writeHead(response.status, Object.fromEntries(response.headers)).end(Buffer.from(await response.arrayBuffer()));
    } catch (error) {
        console.error(error);
        outgoing.writeHead(500).end();
    }
}).listen(Number(process.env.PORT ?? "5180"), "127.0.0.1");
