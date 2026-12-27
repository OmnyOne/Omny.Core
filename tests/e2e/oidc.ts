import { createHash, randomBytes } from "node:crypto";
import { expect, type Page, type APIRequestContext } from "./fixtures.ts";

export async function signIn(page: Page, request: APIRequestContext, username: string, gatewayUrl: string, issuer: string) {
    const response = await request.get(new URL("/.well-known/openid-configuration", issuer).href);
    expect(response.ok()).toBeTruthy();
    const discovery = await response.json();
    expect(discovery.issuer).toBe(issuer);

    const redirect = new URL("/auth/test-callback", gatewayUrl);
    redirect.hostname = "127.0.0.1";
    const verifier = randomBytes(32).toString("base64url");
    const state = randomBytes(24).toString("base64url");
    const resource = "urn:omny:sample";
    const authorization = new URL(discovery.authorization_endpoint);
    authorization.search = new URLSearchParams({
        client_id: "omny-playwright",
        response_type: "code",
        scope: "openid profile",
        resource,
        redirect_uri: redirect.href,
        state,
        code_challenge_method: "S256",
        code_challenge: createHash("sha256").update(verifier).digest("base64url")
    }).toString();

    await page.goto(authorization.href);
    await page.locator("input[name=login]").fill(username);
    await page.locator("input[name=password]").fill("test-only");
    await page.getByRole("button", { name: /sign.in|login/i }).click();
    const consent = page.getByRole("button", { name: "Continue", exact: true });
    await consent.click();
    await page.waitForURL(url => url.origin === redirect.origin && url.pathname === redirect.pathname);
    const callback = new URL(page.url());
    expect(callback.searchParams.get("state")).toBe(state);
    const code = callback.searchParams.get("code");
    expect(code).toBeTruthy();

    const token = await request.post(discovery.token_endpoint, {
        form: { client_id: "omny-playwright", grant_type: "authorization_code", code: code!,
            redirect_uri: redirect.href, code_verifier: verifier, resource }
    });
    expect(token.ok()).toBeTruthy();
    return (await token.json()).access_token as string;
}
