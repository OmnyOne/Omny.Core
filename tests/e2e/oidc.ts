import { createHash, randomBytes } from "node:crypto";
import { expect, type Page, type APIRequestContext } from "./fixtures.ts";

export async function signIn(page: Page, request: APIRequestContext, username: string, gatewayUrl: string, issuer: string) {
    const pool = process.env.OMNY_COGNITO_POOL_ID!;
    const endpoint = process.env.OMNY_COGNITO_ENDPOINT!;
    const response = await request.get(`${endpoint.replace(/\/$/, "")}/${pool}/.well-known/openid-configuration`);
    expect(response.ok()).toBeTruthy();
    const discovery = await response.json();
    expect(discovery.issuer).toBe(issuer);

    const redirect = new URL("/auth/oidc/callback", gatewayUrl);
    const callbackOrigin = redirect.origin;
    await page.route(url => url.origin === callbackOrigin && url.pathname === redirect.pathname,
        route => route.fulfill({ status: 200, contentType: "text/html", body: "<!doctype html><title>Signed in</title>" }));
    const verifier = randomBytes(32).toString("base64url");
    const state = randomBytes(24).toString("base64url");
    const authorization = new URL(discovery.authorization_endpoint);
    authorization.search = new URLSearchParams({
        client_id: process.env.OMNY_OIDC_CLIENT_ID!,
        response_type: "code",
        scope: "openid email profile",
        redirect_uri: redirect.href,
        state,
        code_challenge_method: "S256",
        code_challenge: createHash("sha256").update(verifier).digest("base64url")
    }).toString();

    await page.goto(authorization.href);
    await page.locator("input[name=username]").fill(username.includes("@") ? username : `${username}@example.test`);
    await page.locator("input[name=password]").fill("OmnyLocal!2026");
    await page.getByRole("button", { name: /sign in|login/i }).click();
    await page.waitForURL(url => url.origin === redirect.origin && url.pathname === redirect.pathname);
    const callback = new URL(page.url());
    expect(callback.searchParams.get("state")).toBe(state);
    const code = callback.searchParams.get("code");
    expect(code).toBeTruthy();

    const token = await request.post(discovery.token_endpoint, {
        form: { client_id: process.env.OMNY_OIDC_CLIENT_ID!, grant_type: "authorization_code", code: code!,
            redirect_uri: redirect.href, code_verifier: verifier }
    });
    expect(token.ok()).toBeTruthy();
    return (await token.json()).access_token as string;
}

export async function signInWithBff(page: Page, username: string, gatewayUrl: string) {
    const gateway = new URL(gatewayUrl);
    const login = new URL("/auth/oidc/login", gateway);
    login.searchParams.set("returnUrl", "/");
    await page.goto(login.href);
    await page.locator("input[name=username]").fill(username.includes("@") ? username : `${username}@example.test`);
    await page.locator("input[name=password]").fill("OmnyLocal!2026");
    await page.getByRole("button", { name: /sign in|login/i }).click();
    await page.waitForURL(url => url.origin === gateway.origin && url.pathname === "/");
    return page.evaluate(async () => {
        const response = await fetch("/auth/session", { credentials: "same-origin" });
        return { status: response.status, body: response.ok ? await response.json() : null };
    });
}
