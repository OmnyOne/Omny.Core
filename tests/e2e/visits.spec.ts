import { randomUUID } from "node:crypto";
import { expect, test } from "@playwright/test";

test("a Blazor submission is stored by the generated event handler", async ({ page, request }) => {
    const name = `Visitor ${randomUUID()}`;
    await page.goto("/");
    await expect(page.getByRole("heading", { name: "Visit book" })).toBeVisible();
    await page.getByRole("textbox", { name: "Name" }).fill(name);
    await page.getByRole("button", { name: "Sign the visit book" }).click();
    await expect(page.getByRole("list", { name: "Visits" }).getByText(name, { exact: true })).toBeVisible();
    await page.reload();
    await expect(page.getByText(name, { exact: true })).toBeVisible();
    const response = await request.get("/api/visits");
    expect(response.ok()).toBeTruthy();
    expect(await response.json()).toContainEqual(expect.objectContaining({ name }));
    const otherTenant = await request.get("/api/visits", { headers: { Host: "127.0.0.1" } });
    expect(otherTenant.ok()).toBeTruthy();
    expect(await otherTenant.json()).not.toContainEqual(expect.objectContaining({ name }));
});

test("gateway forwards API and auth paths and rejects an unknown tenant", async ({ request }) => {
    expect(await (await request.get("/api/status")).json()).toEqual({ status: "ok" });
    expect((await request.get("/auth/session")).status()).toBe(401);
    expect((await request.get("/api/missing")).status()).toBe(404);
    expect((await request.get("/api")).status()).toBe(404);
    expect((await request.get("/api/visits", { headers: { Host: "unknown.example" } })).status()).toBe(404);
    expect((await request.post("/api/visits", { data: " " })).status()).toBe(400);
});

test("TypeScript receives the Postgres URL through Aspire", async ({ request }) => {
    test.skip(process.env.OMNY_ENABLE_TYPESCRIPT !== "1", "The TypeScript resource is optional.");
    const response = await request.get("/typescript/status");
    expect(response.ok()).toBeTruthy();
    expect(await response.json()).toEqual({ tenant: "sample", databaseConfigured: true });
});

test("a committed visit reaches the durable handler with the request source ID", async ({ request }) => {
    const created = await request.post("/api/visits", { data: `Outbox ${randomUUID()}` });
    expect(created.status()).toBe(201);
    const source = created.headers()["x-request-id"];
    expect(source).toMatch(/^[a-f0-9]{32}$/);
    const { id } = await created.json();
    await expect.poll(async () => {
        const response = await request.get(`/api/visits/${id}/receipt`);
        return response.ok() ? (await response.json()).sourceId : undefined;
    }).toBe(source);
});
