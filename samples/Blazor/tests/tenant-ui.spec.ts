import { test, expect } from "../../../tests/e2e/fixtures.ts";

test("the SPA lazy-loads the C# tenant plugin's frontend module", async ({ page, baseURL }) => {
    test.skip(process.env.OMNY_FRONTEND === "react", "React has separate tenant-module browser coverage.");
    const url = new URL(baseURL!);
    url.hostname = "localhost";
    const module = page.waitForResponse(response =>
        /^\/tenant-ui-source\/seasonal-tennis\.[a-z0-9]+\.mjs$/.test(new URL(response.url()).pathname));
    await page.goto(url.href);
    await expect(page.getByText("Seasonal tennis · America/Toronto")).toBeVisible();
    expect((await module).ok()).toBe(true);
});
