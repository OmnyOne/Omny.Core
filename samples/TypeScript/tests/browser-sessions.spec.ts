import { test, expect } from "../../../tests/e2e/fixtures.ts";
import { signIn } from "../../../tests/e2e/oidc.ts";

test("C# and TypeScript share, rotate, and revoke domain-bound browser sessions", async ({ page, context, request, baseURL }) => {
    const issuer = process.env.OMNY_OIDC_URL;
    test.skip(!issuer || process.env.OMNY_ENABLE_TYPESCRIPT === "0", "Both hosts and local Cognito are required.");
    const aliceSubject = process.env.OMNY_COGNITO_ALICE_SUBJECT;
    expect(aliceSubject).toBeTruthy();
    const bearer = await signIn(page, request, "alice", baseURL!, issuer!);
    const origin = new URL(baseURL!);
    origin.hostname = "localhost";
    await page.goto(new URL("/", origin).href);

    const browser = (path: string, method = "GET", useCsrf = true, token?: string) =>
        page.evaluate(async ({ path, method, useCsrf, token }) => {
            const headers = new Headers();
            if (method !== "GET" && useCsrf) headers.set("X-Omny-CSRF", "1");
            if (token) headers.set("Authorization", `Bearer ${token}`);
            const result = await fetch(path, { method, headers });
            return { status: result.status, body: result.ok && result.status !== 204 && method === "GET" ? await result.json() : null };
        }, { path, method, useCsrf, token });
    const readCookie = async () => (await context.cookies(origin.href)).find(item => item.name === "__Host-omny_session");

    expect((await browser("/auth/session", "POST", false, bearer)).status).toBe(403);
    expect((await browser("/auth/session", "POST", true, bearer)).status).toBe(204);
    const first = await readCookie();
    expect(first).toMatchObject({ httpOnly: true, secure: true, sameSite: "Strict", path: "/", domain: "localhost" });
    expect((await browser("/api/sample/courts")).status).toBe(204);
    expect(await browser("/api/sample/session")).toEqual({ status: 200, body: {
        userId: JSON.parse(Buffer.from(bearer.split(".")[1]!, "base64url").toString()).sub
    } });
    const replay = (path: string, value: string, extra: Record<string, string> = {}) =>
        request.get(new URL(path, origin).href, { headers: { Cookie: `__Host-omny_session=${value}`, ...extra } });
    expect((await replay("/auth/session", first!.value, { Host: "club.example.test" })).status()).toBe(401);
    expect((await replay("/auth/session", first!.value, { Authorization: "Bearer invalid" })).status()).toBe(401);
    expect((await request.post(new URL("/api/sample/session/refresh", origin).href, {
        headers: { Cookie: `__Host-omny_session=${first!.value}`, Origin: "http://outside.example", "X-Omny-CSRF": "1" }
    })).status()).toBe(403);
    expect((await request.post(new URL("/api/sample/session/refresh", origin).href, {
        headers: { Cookie: `__Host-omny_session=${first!.value}`, Origin: origin.origin, "X-Omny-CSRF": "1" }
    })).status()).toBe(403);
    expect((await browser("/api/sample/session/refresh", "POST", false)).status).toBe(403);
    expect((await browser("/api/sample/session/refresh", "POST")).status).toBe(204);
    expect((await readCookie())?.value).not.toBe(first!.value);
    expect((await replay("/auth/session", first!.value)).status()).toBe(401);
    expect(await browser("/auth/session")).toEqual({ status: 200, body: { authenticated: true, userId: aliceSubject } });
    expect((await browser("/auth/session/refresh", "POST")).status).toBe(204);
    expect((await browser("/api/sample/session")).status).toBe(200);
    expect((await browser("/api/sample/session", "DELETE")).status).toBe(204);
    expect(await readCookie()).toBeUndefined();
    expect((await browser("/auth/session")).status).toBe(401);

    expect((await browser("/api/sample/session", "POST", true, bearer)).status).toBe(204);
    expect((await browser("/auth/session")).status).toBe(200);
    expect((await browser("/auth/session", "DELETE")).status).toBe(204);
    expect((await browser("/api/sample/session")).status).toBe(401);

    expect((await browser("/auth/session", "POST", true, bearer)).status).toBe(204);
    const shared = (await readCookie())!.value;
    const rotate = (path: string) => request.post(new URL(path, origin).href, {
        headers: {
            Origin: origin.origin, "Sec-Fetch-Site": "same-origin",
            "X-Omny-CSRF": "1", Cookie: `__Host-omny_session=${shared}`
        }
    });
    const rotations = await Promise.all([rotate("/auth/session/refresh"), rotate("/api/sample/session/refresh")]);
    expect(rotations.map(result => result.status()).sort()).toEqual([204, 401]);

    const createStoredSession = async (path: string) => {
        await request.clearCookies();
        const response = await request.post(new URL(path, origin).href, {
            headers: {
                Authorization: `Bearer ${bearer}`, Origin: origin.origin,
                "Sec-Fetch-Site": "same-origin", "X-Omny-CSRF": "1"
            }
        });
        expect(response.status()).toBe(204);
        return /__Host-omny_session=([A-Za-z0-9_-]{43})/.exec(response.headers()["set-cookie"] ?? "")?.[1];
    };
    const csharpSession = await createStoredSession("/auth/session");
    const typescriptSession = await createStoredSession("/api/sample/session");
    expect(csharpSession).toBeTruthy();
    expect(typescriptSession).toBeTruthy();
    await request.clearCookies();
    expect((await replay("/auth/session", csharpSession!)).status()).toBe(200);
    expect((await replay("/api/sample/session", typescriptSession!)).status()).toBe(200);
    const revokeAll = await request.delete(new URL("/auth/sessions", origin).href, {
        headers: {
            Cookie: `__Host-omny_session=${csharpSession}`, Origin: origin.origin,
            "Sec-Fetch-Site": "same-origin", "X-Omny-CSRF": "1"
        }
    });
    expect(revokeAll.status()).toBe(204);
    expect((await replay("/auth/session", csharpSession!)).status()).toBe(401);
    expect((await replay("/api/sample/session", typescriptSession!)).status()).toBe(401);

    const csharpSecond = await createStoredSession("/auth/session");
    const typescriptSecond = await createStoredSession("/api/sample/session");
    await request.clearCookies();
    const revokeFromTypescript = await request.delete(new URL("/api/sample/sessions", origin).href, {
        headers: {
            Cookie: `__Host-omny_session=${typescriptSecond}`, Origin: origin.origin,
            "Sec-Fetch-Site": "same-origin", "X-Omny-CSRF": "1"
        }
    });
    expect(revokeFromTypescript.status()).toBe(204);
    expect((await replay("/auth/session", csharpSecond!)).status()).toBe(401);
    expect((await replay("/api/sample/session", typescriptSecond!)).status()).toBe(401);
});
