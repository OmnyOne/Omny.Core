import { test, expect } from "../../../tests/e2e/fixtures.ts";

test("scheduling uses tenant, subtype, type, and default precedence", async ({ request }) => {
    const courts = "/api/scheduling/courts/2027-01-15";
    const seasonal = await request.get(courts, { headers: { Host: "localhost" } });
    expect(seasonal.ok()).toBeTruthy();
    expect(await seasonal.json()).toMatchObject({
        scope: "subtype/tennis/seasonal", route: "seasonal-court", slotMinutes: 90, open: false
    });

    const customer = await request.get(courts, { headers: { Host: "127.0.0.1" } });
    expect(customer.ok()).toBeTruthy();
    expect(await customer.json()).toMatchObject({
        scope: "tenant/sample-alternate", route: "customer-court", slotMinutes: 75, advanceDays: 5, open: true
    });

    const allYear = { headers: { Host: "all-year.example.test" } };
    const tennis = await request.get(courts, allYear);
    expect(tennis.ok()).toBeTruthy();
    expect(await tennis.json()).toMatchObject({
        scope: "type/tennis", route: "court", slotMinutes: 60, open: true
    });

    const generic = { headers: { Host: "generic.example.test" } };
    expect((await request.get(courts, generic)).status()).toBe(404);
    const defaults = await request.get("/api/scheduling/rules", generic);
    expect(defaults.ok()).toBeTruthy();
    expect(await defaults.json()).toMatchObject({ scope: "default", slotMinutes: 30 });
    expect((await request.get(courts, { headers: { Host: "unknown.example.test" } })).status()).toBe(404);
    expect((await request.get("/api/scheduling/courts/2027-02-30", allYear)).status()).toBe(400);
});
