import { writeFile } from "node:fs/promises";
import { test, expect } from "../../../tests/e2e/fixtures.ts";

test("OpenAPI lists generated route, body, and optional query parameters", async ({ request }, info) => {
    const response = await request.get("/api/openapi/v1.json");
    expect(response.status()).toBe(200);
    const document = await response.json();
    const artifact = info.outputPath("omny-openapi.json");
    await writeFile(artifact, JSON.stringify(document, null, 2) + "\n");
    await info.attach("OpenAPI document", { path: artifact, contentType: "application/json" });
    expect(document.openapi).toMatch(/^3\./);

    const receipt = document.paths["/api/visits/{id}/receipt"].get;
    expect(receipt).toMatchObject({ operationId: "getVisitReceipt", summary: "Get a visit receipt",
        parameters: [{ name: "id", in: "path", required: true, description: "The ID returned when the visit was recorded." }] });
    expect(document.paths["/api/visits"].post).toMatchObject({
        operationId: "recordVisit",
        requestBody: { required: true, content: { "text/plain": { schema: expect.objectContaining({ type: "string" }) } } }
    });
    expect(document.paths["/api/visits"].get.parameters).toContainEqual(expect.objectContaining({
        name: "limit", in: "query", description: "Maximum number of visits to return."
    }));
    expect((await request.get("/api/visits?limit=invalid")).status()).toBe(400);
    expect((await request.get("/api/visits?limit=1")).status()).toBe(200);
});
