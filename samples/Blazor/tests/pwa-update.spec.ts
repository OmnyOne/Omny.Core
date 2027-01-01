import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { test, expect } from "../../../tests/e2e/fixtures.ts";

const tenantUi = await readFile(new URL("../wwwroot/assets/tenant-ui.mjs", import.meta.url), "utf8");
const serviceWorkerTemplate = await readFile(new URL("../../Pwa/service-worker.js", import.meta.url), "utf8");

test("a new Blazor PWA release reloads an already controlled tab once", async ({ page }) => {
    let release = "one";
    const server = createServer(async (request, response) => {
        const pathname = new URL(request.url ?? "/", "http://localhost").pathname;
        let body: string;
        let contentType = "text/plain; charset=utf-8";
        if (pathname === "/" || pathname === "/index.html") {
            contentType = "text/html; charset=utf-8";
            body = `<!doctype html><title>Blazor PWA</title><script>sessionStorage.setItem("blazor-pwa-loads", String(Number(sessionStorage.getItem("blazor-pwa-loads") || 0) + 1))</script><p id="release">${release}</p><script type="module" src="/assets/tenant-ui.mjs"></script>`;
        } else if (pathname === "/assets/tenant-ui.mjs") {
            contentType = "text/javascript; charset=utf-8";
            body = tenantUi;
        } else if (pathname === "/service-worker.js") {
            contentType = "text/javascript; charset=utf-8";
            const configuration = { cachePrefix: "omny-blazor-test-", release: `browser-test-${release}`, shell: ["/"], modules: [] };
            body = `const configuration = ${JSON.stringify(configuration)};\n${serviceWorkerTemplate}`;
        } else if (pathname === "/pwa-release.json") {
            contentType = "application/json; charset=utf-8";
            body = JSON.stringify({ release });
        } else if (pathname === "/api/tenant") {
            response.writeHead(404).end();
            return;
        } else {
            response.writeHead(404).end();
            return;
        }

        response.writeHead(200, {
            "Content-Type": contentType,
            "Cache-Control": "no-store",
            "Service-Worker-Allowed": "/"
        }).end(body);
    });

    await new Promise<void>(resolveListen => server.listen(0, "127.0.0.1", resolveListen));
    try {
        const address = server.address();
        if (!address || typeof address === "string") throw new Error("Could not open the local Blazor PWA test server.");
        await page.goto(`http://127.0.0.1:${address.port}/`);
        await expect(page.locator("#release")).toHaveText("one");
        await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);

        await page.reload();
        await expect(page.locator("#release")).toHaveText("one");
        await expect.poll(() => page.evaluate(() => sessionStorage.getItem("blazor-pwa-loads"))).toBe("2");

        release = "two";
        await page.evaluate(async () => {
            const registration = await navigator.serviceWorker.getRegistration();
            if (!registration) throw new Error("Blazor PWA service worker registration was lost.");
            await registration.update();
        });
        await expect(page.locator("#release")).toHaveText("two", { timeout: 15_000 });
        await expect.poll(() => page.evaluate(() => sessionStorage.getItem("blazor-pwa-loads"))).toBe("3");
    } finally {
        // The browser can hold a spare connection open, and close() alone would wait for it.
        const closed = new Promise<void>((resolveClose, reject) => server.close(error => error ? reject(error) : resolveClose()));
        server.closeAllConnections();
        await closed;
    }
});
