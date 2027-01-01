import { test, expect } from "../../../tests/e2e/fixtures.ts";
import type { APIRequestContext, Page } from "../../../tests/e2e/fixtures.ts";

const sessions = [
    { ageGroup: "Ages 6 to 8", location: "North hall", time: "09:00" },
    { ageGroup: "Ages 6 to 8", location: "South hall", time: "13:00" },
    { ageGroup: "Ages 9 to 11", location: "North hall", time: "10:30" }
];
const notes = "Medication or other important information";
const agreement = "I have read the disclaimer below";
const disclaimer = "Activities carry some risk of injury.";

const optionsOf = (page: Page, label: string) => page.getByLabel(label).locator("option").allTextContents();

test("a manager extends the registration form and a participant completes it", async ({ page, request }) => {
    await page.goto("/");
    await page.getByLabel("Program name").fill("Summer program");
    for (const [index, session] of sessions.entries()) {
        if (index) await page.getByRole("button", { name: "Add session" }).click();
        await page.getByLabel("Age group").nth(index).fill(session.ageGroup);
        await page.getByLabel("Location").nth(index).fill(session.location);
        await page.getByLabel("Time").nth(index).fill(session.time);
    }
    await page.getByRole("button", { name: "Create program" }).click();

    await expect(page.getByText("Version 1", { exact: true })).toBeVisible();
    const program = new URL(page.url()).pathname.split("/")[2];
    for (const name of ["Participant name", "Age group", "Location", "Time"]) {
        const field = page.getByRole("listitem", { name, exact: true });
        await expect(field.getByText("Set by the application")).toBeVisible();
        await expect(field.getByRole("button")).toHaveCount(0);
        await expect(field.getByRole("textbox")).toHaveCount(0);
    }

    const fields = page.getByRole("listitem");
    await page.getByRole("button", { name: "Add long text" }).click();
    await fields.nth(4).getByLabel("Label").fill(notes);
    await expect(fields.nth(4).getByRole("button", { name: "Move up" })).toHaveCount(0);
    await page.getByRole("button", { name: "Add read-only text" }).click();
    await fields.nth(5).getByLabel("Text to show").fill(disclaimer);
    await page.getByRole("button", { name: "Add checkbox" }).click();
    await page.getByRole("button", { name: "Save form" }).click();
    await expect(fields.nth(6).getByText("Enter a label.")).toBeVisible();
    await fields.nth(6).getByLabel("Label").fill(agreement);
    await fields.nth(6).getByLabel("Must be checked").check();
    await fields.nth(6).getByRole("button", { name: "Move up" }).click();
    await expect(fields.nth(5).getByLabel("Label")).toHaveValue(agreement);
    await page.getByRole("button", { name: "Save form" }).click();
    await expect(page.getByText("Version 2", { exact: true })).toBeVisible();
    await attach(page, "editor");

    await page.goto(`/programs/${program}/register`);
    await expect(page.getByLabel("Age group")).toBeEnabled();
    await expect(page.getByLabel("Location")).toBeDisabled();
    await expect(page.getByLabel("Time")).toBeDisabled();
    await attach(page, "register-start");
    await page.getByLabel("Age group").selectOption("Ages 6 to 8");
    await expect(page.getByLabel("Location")).toBeEnabled();
    expect(await optionsOf(page, "Location")).toEqual(["Choose…", "North hall", "South hall"]);
    await expect(page.getByLabel("Time")).toBeDisabled();
    await page.getByLabel("Location").selectOption("South hall");
    await expect(page.getByLabel("Time")).toBeEnabled();
    expect(await optionsOf(page, "Time")).toEqual(["Choose…", "13:00"]);
    await page.getByLabel("Time").selectOption("13:00");

    await page.getByLabel("Age group").selectOption("Ages 9 to 11");
    await expect(page.getByLabel("Time")).toBeDisabled();
    await expect.poll(() => optionsOf(page, "Location")).toEqual(["Choose…", "North hall"]);
    await expect(page.getByLabel("Location")).toHaveValue("");
    await page.getByLabel("Location").selectOption("North hall");
    await expect(page.getByLabel("Time")).toBeEnabled();
    await page.getByLabel("Time").selectOption("10:30");

    await page.getByLabel(notes).fill("Carries an inhaler");
    await expect(page.getByText(disclaimer)).toBeVisible();
    await page.getByRole("button", { name: "Register" }).click();
    await expect(page.getByText("Participant name is required.")).toBeVisible();
    await expect(page.getByText(`Check "${agreement}" to continue.`)).toBeVisible();
    await attach(page, "register-errors");
    await page.getByLabel("Participant name").fill("Sam Example");
    await page.getByLabel(agreement).check();
    await page.getByRole("button", { name: "Register" }).click();
    await expect(page.getByText("Your answers have been sent.")).toBeVisible();

    await page.goto(`/programs/${program}/registrations`);
    await expect(page.getByText("Form version 2")).toBeVisible();
    await expect(page.getByRole("definition")).toHaveText(["Sam Example", "Ages 9 to 11", "North hall", "10:30", "Carries an inhaler", "Yes"]);

    const stored = await (await request.get(`/api/forms/${program}`)).json();
    const unlocked = stored.fields.map(({ locked, pinned, ...field }: Record<string, unknown>) => field);
    const forged = await request.post(`/api/forms/${program}/versions`, { data: { baseVersion: 2, fields: unlocked } });
    expect(forged.status()).toBe(422);
});

test("a manager makes one added field depend on another", async ({ page, request }) => {
    const program = await create(request);
    await page.goto(`/programs/${program}/form`);
    await page.getByRole("button", { name: "Add checkbox" }).click();
    const fields = page.getByRole("listitem");
    await fields.nth(4).getByLabel("Label").fill("Borrow equipment");
    await page.getByRole("button", { name: "Add short text" }).click();
    await fields.nth(5).getByLabel("Label").fill("Equipment size");
    await fields.nth(5).getByLabel("Required").check();
    await fields.nth(5).getByLabel("Enable this field").selectOption({ label: "When: Borrow equipment" });
    await expect(fields.nth(5).getByLabel("Condition")).toHaveValue("answered");
    await fields.nth(5).getByRole("button", { name: "Move up" }).click();
    await page.getByRole("button", { name: "Save form" }).click();
    await expect(page.getByText("It can only use fields above it.")).toBeVisible();
    await fields.nth(4).getByRole("button", { name: "Move down" }).click();
    await page.getByRole("button", { name: "Save form" }).click();
    await expect(page.getByText("Saved as version 2.")).toBeVisible();

    await page.goto(`/programs/${program}/register`);
    const size = page.getByLabel("Equipment size");
    await expect(size).toBeDisabled();
    await page.getByLabel("Borrow equipment").check();
    await expect(size).toBeEnabled();
    await size.fill("Small");
    await page.getByLabel("Borrow equipment").uncheck();
    await expect(size).toBeDisabled();
    await expect(size).toHaveValue("");
});

test("a form that changes while it is open moves to the new version and keeps its answers", async ({ page, request }) => {
    const program = await create(request);
    await page.goto(`/programs/${program}/register`);
    await page.getByLabel("Participant name").fill("Sam Example");
    await page.getByLabel("Age group").selectOption("Ages 9 to 11");
    await page.getByLabel("Location").selectOption("North hall");
    await page.getByLabel("Time").selectOption("10:30");
    const form = await (await request.get(`/api/forms/${program}`)).json();
    const saved = await request.post(`/api/forms/${program}/versions`, {
        data: { baseVersion: 1, fields: [...form.fields, { id: "agree", type: "checkbox", label: agreement, required: true }] }
    });
    expect(saved.status()).toBe(201);
    await page.getByRole("button", { name: "Register" }).click();
    await expect(page.getByText("This form has been updated.")).toBeVisible();
    await expect(page.getByLabel("Participant name")).toHaveValue("Sam Example");
    await expect(page.getByLabel("Time")).toBeEnabled();
    await expect(page.getByLabel("Time")).toHaveValue("10:30");
    await page.getByLabel(agreement).check();
    await page.getByRole("button", { name: "Register" }).click();
    await expect(page.getByText("Your answers have been sent.")).toBeVisible();
});

test("both backends answer with the same JSON", async ({ request, playwright }, info) => {
    const other = (info.config.metadata.targets as Array<{ name: string; url: string }>)
        .find(target => target.name.split("-")[0] !== info.project.name.split("-")[0]);
    test.skip(!other, "This needs both backends");
    const peer = await playwright.request.newContext({ baseURL: other!.url });
    const transcript = async (api: APIRequestContext) => {
        const program = await create(api);
        const results: unknown[] = [];
        const call = async (path: string, data?: unknown) => {
            const response = data === undefined ? await api.get(`/api/forms/${program}${path}`) : await api.post(`/api/forms/${program}${path}`, { data });
            const text = (await response.text()).replaceAll(program, "program").replace(/"(id|submittedAt)":"[^"]{20,}"/g, '"$1":"any"');
            results.push(response.status(), text ? JSON.parse(text) : "");
        };
        const form = await (await api.get(`/api/forms/${program}`)).json();
        const added = [
            { id: "level", type: "shortText", label: "Level", maxLength: 5, help: "“Beginner” & up" },
            { id: "why", type: "longText", label: "Why?", enabledWhen: { all: [{ field: "level", op: "notEquals", value: "a" }] } },
            { id: "ok", type: "checkbox", label: "OK", required: false }
        ];
        await call("");
        await call("/options/ageGroup", { answers: {} });
        await call("/options/time", { answers: { ageGroup: "Ages 6 to 8", location: "South hall" } });
        await call("/options/time", { answers: { location: "South hall" } });
        await call("/versions", { baseVersion: 1, fields: [...form.fields, ...added] });
        await call("/versions", { baseVersion: 2, fields: [{}, { id: "x", type: "select", label: "X", locked: true }, ...form.fields] });
        await call("/versions", { baseVersion: 1, fields: form.fields });
        await call("/versions");
        await call("/versions/1");
        await call("/versions/9");
        await call("/submissions", { version: 2, answers: { ageGroup: "Ages 6 to 8", location: "Elsewhere", time: "13:00", level: "too long", why: 5, nope: true } });
        await call("/submissions", { version: 2, answers: { participant: "Zoë", ageGroup: "Ages 6 to 8", location: "South hall", time: "13:00", level: "b", why: "", ok: false } });
        await call("/submissions");
        return results;
    };
    expect(await transcript(request)).toEqual(await transcript(peer));
    await peer.dispose();
});

async function create(request: APIRequestContext): Promise<string> {
    const response = await request.post("/api/programs", { data: { name: "Autumn program", sessions } });
    expect(response.status()).toBe(201);
    return (await response.json()).id;
}

async function attach(page: Page, name: string) {
    await test.info().attach(name, { body: await page.screenshot({ fullPage: true }), contentType: "image/png" });
}
