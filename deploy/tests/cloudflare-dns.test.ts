import assert from "node:assert/strict";
import test from "node:test";
import { checkCloudflareNames, createCloudflareCnameProvider } from "../cloudflare-dns.ts";

const inputs = { apiToken: "test-token", zoneId: "zone", name: "app.example.test", target: "new.cloudfront.net" };

function zone(...records: Record<string, unknown>[]) {
    const calls: { method: string; path: string; body?: any }[] = [];
    const fetcher = async (input: string | URL | Request, init?: RequestInit) => {
        const url = new URL(String(input));
        const method = init?.method ?? "GET";
        assert.equal(new Headers(init?.headers).get("authorization"), "Bearer test-token");
        calls.push({ method, path: url.pathname, ...(init?.body ? { body: JSON.parse(String(init.body)) } : {}) });
        return Response.json({ success: true, result: method === "GET" ? records : { id: "new-record" } });
    };
    return { calls, provider: createCloudflareCnameProvider(fetcher), fetcher };
}

test("a missing record is created without Cloudflare's proxy, and removed with the stack", async () => {
    const { calls, provider } = zone();
    const { id, outs } = await provider.create(inputs);
    assert.equal(id, "new-record");
    assert.equal(outs!.created, true);
    assert.deepEqual(calls[1]!.body, { type: "CNAME", name: inputs.name, content: inputs.target, proxied: false, ttl: 1, comment: "Managed by the deployment" });
    await provider.delete!(id, outs!);
    assert.equal(calls.at(-1)!.method, "DELETE");
});

test("a record that already fits is kept, now and when the stack is deleted", async () => {
    const { calls, provider } = zone({ id: "old", type: "CNAME", name: inputs.name, content: "new.cloudfront.net", proxied: false });
    const { id, outs } = await provider.create(inputs);
    await provider.delete!(id, outs!);
    assert.deepEqual(calls.map(call => call.method), ["GET"]);
});

test("a record for another distribution, or behind the proxy, is corrected", async () => {
    for (const record of [{ content: "old.cloudfront.net", proxied: false }, { content: "new.cloudfront.net", proxied: true }]) {
        const { calls, provider } = zone({ id: "old", type: "CNAME", name: inputs.name, ...record });
        assert.equal((await provider.create(inputs)).id, "old");
        assert.equal(calls[1]!.method, "PATCH");
        assert.equal(calls[1]!.body.proxied, false);
    }
});

test("a record for anything else stops the deployment and stays", async () => {
    for (const record of [{ type: "A", content: "192.0.2.1" }, { type: "CNAME", content: "site.example.net" }, { type: "CNAME", content: "cloudfront.net.example.test" }]) {
        const { calls, provider, fetcher } = zone({ id: "other", name: inputs.name, ...record });
        await assert.rejects(async () => provider.create(inputs), /already has a DNS record for something else/);
        await assert.rejects(checkCloudflareNames("test-token", "zone", [inputs.name], fetcher), /already has a DNS record/);
        assert.ok(calls.every(call => call.method === "GET"));
    }
});

test("a token without access names the permission it needs, and not the token", async () => {
    const provider = createCloudflareCnameProvider(async () =>
        Response.json({ success: false, errors: [{ message: "Authentication error" }] }, { status: 403 }));
    await assert.rejects(async () => provider.create(inputs), (error: Error) =>
        /Authentication error.*DNS Edit/.test(error.message) && !error.message.includes("test-token"));
});
