import { test, expect } from "../../../tests/e2e/fixtures.ts";

test("the React release installs its PWA and reopens the offline shell", async ({ page, context, baseURL }) => {
    test.skip(process.env.OMNY_FRONTEND !== "react", "React release required");
    const url = new URL(baseURL!);
    url.hostname = "localhost";
    await page.goto(url.href);
    await expect(page.getByText("Seasonal tennis · America/Toronto")).toBeVisible();
    await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
    await context.setOffline(true);
    await page.reload();
    await expect(page.getByRole("heading", { name: "Visit book" })).toBeVisible();
    await expect(page.getByText("Seasonal tennis · America/Toronto")).toHaveCount(0);
});
