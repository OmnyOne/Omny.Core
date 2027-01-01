import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { extname, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { test, expect } from "../../../tests/e2e/fixtures.ts";

const releaseRoot = resolve(fileURLToPath(new URL("../dist", import.meta.url)));
const contentTypes: Record<string, string> = {
    ".html": "text/html; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".mjs": "text/javascript; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".png": "image/png",
    ".webmanifest": "application/manifest+json"
};

test("an updated React release reloads a controlled tab once", async ({ page }) => {
    test.skip(process.env.OMNY_FRONTEND !== "react", "React release required");

    let release = "one";
    const server = createServer(async (request, response) => {
        const pathname = decodeURIComponent(new URL(request.url ?? "/", "http://localhost").pathname);
        const relativePath = pathname === "/" ? "/index.html" : pathname;
        const file = resolve(releaseRoot, `.${relativePath}`);
        if (!file.startsWith(releaseRoot + sep)) {
            response.writeHead(404).end();
            return;
        }

        try {
            let content = await readFile(file);
            if (relativePath === "/index.html") {
                const html = content.toString("utf8");
                const marker = `<script>sessionStorage.setItem("pwa-update-loads", String(Number(sessionStorage.getItem("pwa-update-loads") || 0) + 1))</script><p id="pwa-release">${release}</p>`;
                content = Buffer.from(html.replace("</body>", `${marker}</body>`));
            } else if (relativePath === "/service-worker.js") {
                const script = content.toString("utf8");
                const configuration = script.match(/const configuration = (\{.*\});/);
                if (!configuration) throw new Error("Published service worker configuration was not found.");
                const settings = JSON.parse(configuration[1]);
                settings.release = `browser-test-${release}`;
                content = Buffer.from(script.replace(configuration[1], JSON.stringify(settings)));
            }
            response.writeHead(200, {
                "Content-Type": contentTypes[extname(file)] ?? "application/octet-stream",
                "Cache-Control": "no-store",
                "Service-Worker-Allowed": "/"
            }).end(content);
        } catch {
            response.writeHead(404).end();
        }
    });

    await new Promise<void>(resolveListen => server.listen(0, "127.0.0.1", resolveListen));
    try {
        const address = server.address();
        if (!address || typeof address === "string") throw new Error("Could not open the local PWA test server.");
        await page.goto(`http://127.0.0.1:${address.port}/`);
        await expect(page.locator("#pwa-release")).toHaveText("one");
        await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);

        await page.reload();
        await expect(page.locator("#pwa-release")).toHaveText("one");
        await expect.poll(() => page.evaluate(() => sessionStorage.getItem("pwa-update-loads"))).toBe("2");

        release = "two";
        await page.evaluate(async () => {
            const registration = await navigator.serviceWorker.getRegistration();
            if (!registration) throw new Error("PWA service worker registration was lost.");
            await registration.update();
        });
        await expect(page.locator("#pwa-release")).toHaveText("two", { timeout: 15_000 });
        await expect.poll(() => page.evaluate(() => sessionStorage.getItem("pwa-update-loads"))).toBe("3");
    } finally {
        // The browser can hold a spare connection open, and close() alone would wait for it.
        const closed = new Promise<void>((resolveClose, reject) => server.close(error => error ? reject(error) : resolveClose()));
        server.closeAllConnections();
        await closed;
    }
});
