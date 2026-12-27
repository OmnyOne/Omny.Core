import type { Page } from "../../../tests/e2e/fixtures.ts";

export async function openVisitBook(page: Page) {
    await page.goto("/");
    await page.getByRole("heading", { name: "Visit book" }).waitFor({ state: "visible" });
}

export async function signVisitBook(page: Page, name: string) {
    await page.getByRole("textbox", { name: "Name" }).fill(name);
    await page.getByRole("button", { name: "Sign the visit book" }).click();
    const entry = page.getByRole("list", { name: "Visits" }).getByText(name, { exact: true });
    await entry.waitFor({ state: "visible" });
    return entry;
}
