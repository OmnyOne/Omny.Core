import { test, expect } from "../../../tests/e2e/fixtures.ts";

test("the SPA lazy-loads the C# tenant plugin's frontend module", async ({ page, baseURL }) => {
    const url = new URL(baseURL!);
    url.hostname = "localhost";
    const module = page.waitForResponse(response => /\/tenant-ui(?:-source)?\/.*seasonal-tennis\.mjs$/.test(response.url()));
    await page.goto(url.href);
    await expect(page.getByText("Seasonal tennis · America/Toronto")).toBeVisible();
    expect((await module).ok()).toBe(true);
});
