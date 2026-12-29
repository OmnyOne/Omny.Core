import { expect, test } from "../../../tests/e2e/fixtures.ts";
import { signIn } from "../../../tests/e2e/oidc.ts";

test("TypeScript receives the Postgres URL through Aspire", async ({ request }) => {
    test.skip(process.env.OMNY_ENABLE_TYPESCRIPT === "0", "The TypeScript resource is optional.");
    const response = await request.get("/typescript/status", { headers: { Host: "localhost" } });
    expect(response.ok()).toBeTruthy();
    expect(await response.json()).toEqual({ tenant: "sample", databaseConfigured: true });
});

test("TypeScript validates an OIDC token issued for Bob", async ({ page, request, baseURL }) => {
    const issuer = process.env.OMNY_OIDC_URL;
    test.skip(process.env.OMNY_ENABLE_TYPESCRIPT === "0" || !issuer, "The optional sample or OIDC fixture is disabled.");
    expect((await request.get("/typescript/session")).status()).toBe(401);
    const token = await signIn(page, request, "bob", baseURL!, issuer!);
    const response = await request.get("/typescript/session", { headers: { Authorization: `Bearer ${token}` } });
    expect(response.ok()).toBeTruthy();
    expect(await response.json()).toEqual({ userId: process.env.OMNY_COGNITO_BOB_SUBJECT });
});
