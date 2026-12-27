import { expect, test } from "../../../tests/e2e/fixtures.ts";
import { signIn } from "../../../tests/e2e/oidc.ts";

for (const user of ["alice", "bob"]) {
    test(`OIDC signs in ${user} and the API identifies the authenticated subject`, async ({ page, request, baseURL }) => {
        const issuer = process.env.OMNY_OIDC_URL;
        test.skip(!issuer, "The Aspire test OIDC provider is disabled.");
        const accessToken = await signIn(page, request, user, baseURL!, issuer!);
        const response = await request.get("/auth/session", { headers: { Authorization: `Bearer ${accessToken}` } });
        expect(response.ok()).toBeTruthy();
        expect(await response.json()).toEqual({ authenticated: true, userId: user });
    });
}
