import { test, expect } from "../../../tests/e2e/fixtures.ts";
import { signIn } from "../../../tests/e2e/oidc.ts";

test.skip(process.env.OMNY_ENABLE_TYPESCRIPT === "0", "TypeScript backend is disabled");

test("YARP uses the nested TypeScript route and C# supplies the tenant profile", async ({ request }) => {
    const host = { headers: { Host: "localhost" } };
    const direct = await request.get("/api/tenant", host);
    const nested = await request.get("/api/sample/tenant", host);
    expect(direct.status()).toBe(200);
    expect(nested.status()).toBe(200);
    expect(nested.headers()["cache-control"]).toBe("no-store");
    expect(await direct.json()).toEqual(await nested.json());
    expect(await nested.json()).toEqual({
        id: "sample", type: "tennis", subtype: "seasonal",
        timeZone: "America/Toronto", frontendModule: "seasonal-tennis"
    });

    const fallback = await request.get("/api/sample/tenant", { headers: { Host: "generic.example.test" } });
    expect(fallback.status()).toBe(200);
    expect(await fallback.json()).toEqual({ id: "generic" });
    expect((await request.get("/api/sample/tenant", { headers: { Host: "unregistered.example.test" } })).status()).toBe(404);
});

test("owner, tenant admin, and DB role permissions are isolated", async ({ page, request, baseURL }) => {
    const issuer = process.env.OMNY_OIDC_URL;
    test.skip(!issuer, "Local Floci Cognito configuration is missing.");
    const alice = await signIn(page, request, "alice", baseURL!, issuer!);
    await page.context().clearCookies();
    const bob = await signIn(page, request, "bob", baseURL!, issuer!);
    const call = (path: string, token: string, host = "localhost") =>
        request.get(path, { headers: { Host: host, Authorization: `Bearer ${token}` } });
    expect((await request.get("/api/sample/courts", { headers: { Host: "localhost" } })).status()).toBe(401);
    expect((await call("/api/access/season", alice)).status()).toBe(204);
    expect((await call("/api/access/season", alice, "127.0.0.1")).status()).toBe(403);
    expect((await call("/api/access/season", alice, "club.example.test")).status()).toBe(403);
    expect((await call("/api/access/season", bob, "club.example.test")).status()).toBe(204);
    expect((await call("/api/access/season", bob)).status()).toBe(403);
    expect((await call("/api/sample/courts", bob)).status()).toBe(204);
    expect((await call("/api/access/season", bob, "127.0.0.1")).status()).toBe(204);
});
