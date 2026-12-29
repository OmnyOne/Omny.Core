import { expect, test } from "../../../tests/e2e/fixtures.ts";
import { signIn } from "../../../tests/e2e/oidc.ts";

for (const user of ["alice", "bob"]) {
    test(`Cognito signs in ${user} through PKCE and the API identifies its subject`, async ({ page, request, baseURL }) => {
        const issuer = process.env.OMNY_OIDC_URL;
        test.skip(!issuer, "Local Floci Cognito configuration is missing.");
        const accessToken = await signIn(page, request, user, baseURL!, issuer!);
        const response = await request.get("/auth/session", { headers: { Authorization: `Bearer ${accessToken}` } });
        expect(response.ok()).toBeTruthy();
        const subject = JSON.parse(Buffer.from(accessToken.split(".")[1]!, "base64url").toString()).sub;
        expect(await response.json()).toEqual({ authenticated: true, userId: subject });
    });
}
