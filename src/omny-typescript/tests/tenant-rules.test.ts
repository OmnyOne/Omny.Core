import { strict as assert } from "node:assert";
import { test } from "node:test";
import { createApi, defineApi, TenantResolver, tenantScope, tenantScopes, tenantProfileClient, formatResourceTime } from "../index.ts";

const tenant = { id: "club", type: "tennis", subtype: "seasonal" };

test("tenant scope wins over a less specific database rule; plugin wins within the same scope", async () => {
    const scopes = [...tenantScopes(tenant)];
    assert.deepEqual(scopes, ["tenant/club", "subtype/tennis/seasonal", "type/tennis", "default"]);
    assert.equal(tenantScope.subtype("a/b", "%2F"), "subtype/a%2Fb/%252F");
    const rules = [{ scope: scopes[0]!, value: "tenant plugin" }, { scope: scopes[1]!, value: "subtype plugin" }];
    const lower = { scope: scopes[2]!, value: "type config" };
    const same = { scope: scopes[0]!, value: "tenant config" };
    assert.equal((await new TenantResolver(rules, () => [lower]).resolve(tenant))?.value, "tenant plugin");
    assert.equal((await new TenantResolver(rules, () => [lower, same]).resolve(tenant))?.value, "tenant plugin");
    const defaultRule = { scope: tenantScope.default, value: "default plugin" };
    const specificConfig = { scope: tenantScope.tenant("club"), value: "tenant config" };
    assert.equal((await new TenantResolver([defaultRule], () => [specificConfig]).resolve(tenant))?.value, "tenant config");
    await assert.rejects(new TenantResolver(rules, () => [lower, lower]).resolve(tenant), /Duplicate tenant scope/);
    await assert.rejects(new TenantResolver(rules, () => { throw new Error("Unavailable"); }).resolve(tenant), /Unavailable/);
});

test("shared route chooses the most specific applicable handler and keeps authorization fixed", async () => {
    const domains = new Map([["club.test", tenant], ["other.test", { id: "other" }]]);
    const type = defineApi("GET", "/courts", () => new Response("tennis"), { public: true, scope: tenantScope.type("tennis") });
    const subtype = defineApi("GET", "/courts", () => new Response("seasonal"), {
        public: true, scope: tenantScope.subtype("tennis", "seasonal")
    });
    const app = createApi(domains, [type, subtype]);
    assert.equal(await (await app(new Request("https://club.test/courts"))).text(), "seasonal");
    assert.equal((await app(new Request("https://other.test/courts"))).status, 404);
    assert.equal((await app(new Request("https://unknown.test/courts"))).status, 404);
    assert.throws(() => createApi(domains, [type, type]), /Duplicate tenant scope/);
    assert.throws(() => createApi(domains, [type, { ...subtype, public: false }]), /Conflicting authorization/);
});

test("a host can resolve a portable timezone profile with an explicit absent value", async () => {
    const lookup = tenantProfileClient(async domain => domain === "club.test"
        ? Response.json({ id: "club", timeZone: "America/Toronto", type: "tennis", frontendModule: null })
        : new Response(null, { status: 404 }));
    const signal = new AbortController().signal;
    const profile = await lookup(new URL("https://club.test"), signal);
    assert.equal(profile?.frontendModule, undefined);
    const instant = new Date("2027-07-15T02:30:00Z");
    const options = { day: "numeric" } as const;
    assert.equal(formatResourceTime(profile!, instant, "en-CA", options), "14");
    assert.equal(formatResourceTime({ id: "generic" }, instant, "en-CA", options), undefined);
    assert.equal(await lookup(new URL("https://unknown.test"), signal), undefined);
});
