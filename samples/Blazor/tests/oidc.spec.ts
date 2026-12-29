import { expect, test } from "../../../tests/e2e/fixtures.ts";
import { signIn, signInWithBff } from "../../../tests/e2e/oidc.ts";

test("Cognito PKCE callback establishes and refreshes a server-side browser session", async ({ page, context, baseURL }) => {
    const issuer = process.env.OMNY_OIDC_URL;
    test.skip(!issuer, "Local Floci Cognito configuration is missing.");
    const session = await signInWithBff(page, "alice", baseURL!);
    expect(session).toEqual({ status: 200, body: { authenticated: true, userId: process.env.OMNY_COGNITO_ALICE_SUBJECT } });
    await expect(page.getByRole("link", { name: "Sign out" })).toBeVisible();
    await expect(page.getByText(`Signed in as ${process.env.OMNY_COGNITO_ALICE_SUBJECT}`)).toBeVisible();
    expect(await context.cookies(baseURL!)).toContainEqual(expect.objectContaining({
        name: "__Host-omny_session", httpOnly: true, secure: true, sameSite: "Strict", path: "/"
    }));
    const authCookies = await context.cookies(new URL("/auth", baseURL!).href);
    const sessionCookie = authCookies.find(cookie => cookie.name === "__Host-omny_session");
    expect(authCookies).toContainEqual(expect.objectContaining({
        name: "__Secure-omny_oidc_refresh", httpOnly: true, secure: true, sameSite: "Strict", path: "/auth"
    }));

    const refresh = await page.evaluate(async () => fetch("/auth/session/refresh", {
        method: "POST", credentials: "same-origin", headers: { "X-Omny-CSRF": "1" }
    }).then(response => response.status));
    expect(refresh).toBe(204);
    const rotated = (await context.cookies(baseURL!)).find(cookie => cookie.name === "__Host-omny_session");
    expect(rotated?.value).toBeTruthy();
    expect(rotated?.value).not.toBe(sessionCookie?.value);
    expect(await page.evaluate(async () => {
        const response = await fetch("/auth/session", { credentials: "same-origin" });
        return { status: response.status, body: response.ok ? await response.json() : null };
    })).toEqual({ status: 200, body: { authenticated: true, userId: process.env.OMNY_COGNITO_ALICE_SUBJECT } });
    expect(await page.evaluate(async () => {
        const response = await fetch("/api/sample/session", { credentials: "same-origin" });
        return { status: response.status, body: response.ok ? await response.json() : null };
    })).toEqual({ status: 200, body: { userId: process.env.OMNY_COGNITO_ALICE_SUBJECT } });

    const gatewayOrigin = new URL(baseURL!).origin;
    await page.goto(new URL("/auth/oidc/logout", gatewayOrigin).href);
    await page.waitForURL(url => url.origin === gatewayOrigin && url.pathname === "/");
    await expect(page.getByRole("link", { name: "Sign in" })).toBeVisible();
    await expect(page.getByRole("link", { name: "Sign out" })).toHaveCount(0);
    expect(await page.evaluate(async () => (await fetch("/auth/session")).status)).toBe(401);
    expect(await context.cookies(new URL("/auth", baseURL!).href)).not.toContainEqual(expect.objectContaining({
        name: "__Secure-omny_oidc_refresh"
    }));
});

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
