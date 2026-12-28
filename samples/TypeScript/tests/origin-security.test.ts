import assert from "node:assert/strict";
import test from "node:test";
import { resolveTenantHost } from "../origin-security.ts";

test("origin secret unlocks only the gateway supplied tenant domain", () => {
    const headers = new Headers({
        "x-omny-origin-secret": "gateway-key",
        "x-omny-tenant-domain": "club.example.test"
    });
    assert.equal(resolveTenantHost("gateway-key", headers, "internal.example"), "club.example.test");
});

test("origin secret rejects missing credentials, mismatches, and invalid tenant domains", () => {
    assert.equal(resolveTenantHost("gateway-key", new Headers(), "internal.example"), undefined);
    assert.equal(resolveTenantHost("gateway-key", new Headers({
        "x-omny-origin-secret": "wrong",
        "x-omny-tenant-domain": "club.example.test"
    }), "internal.example"), undefined);
    assert.equal(resolveTenantHost("gateway-key", new Headers({
        "x-omny-origin-secret": "gateway-key",
        "x-omny-tenant-domain": "attacker.example:443"
    }), "internal.example"), undefined);
});

test("local hosts keep using the request host without a configured origin secret", () => {
    assert.equal(resolveTenantHost(undefined, new Headers(), "localhost:3000"), "localhost:3000");
});
