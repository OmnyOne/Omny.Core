import { strict as assert } from "node:assert";
import { test } from "node:test";
import { FormClient, FormEditorSession, FormSession } from "../index.ts";
import type { FormField } from "../index.ts";
import { createFormsHandler, FormService, MemoryFormStore } from "../server.ts";

const slots = [["a", "north", "9"], ["a", "south", "10"], ["b", "north", "11"]];
const distinct = (values: string[]) => [...new Set(values)].map(value => ({ value, label: value }));
const fields: FormField[] = [
    { id: "group", type: "select", label: "Group", required: true, options: distinct(["a", "b"]), locked: true, pinned: true },
    {
        id: "place", type: "select", label: "Place", required: true, optionsFrom: { source: "places", dependsOn: ["group"] },
        enabledWhen: { field: "group", op: "answered" }, locked: true, pinned: true
    },
    {
        id: "time", type: "select", label: "Time", required: true, optionsFrom: { source: "times", dependsOn: ["group", "place"] },
        enabledWhen: { field: "place", op: "answered" }, locked: true, pinned: true
    }
];

async function setup() {
    const available = [...slots];
    const service = new FormService(new MemoryFormStore(), {
        places: ({ answers }) => distinct(available.filter(slot => slot[0] === answers.group).map(slot => slot[1]!)),
        times: ({ answers }) => distinct(available.filter(slot => slot[0] === answers.group && slot[1] === answers.place).map(slot => slot[2]!))
    });
    const created = await service.create("one", { id: "signup", title: "Sign up", fields, editorFieldTypes: ["longText", "checkbox", "content"] });
    assert.equal(created.status, "saved");
    let manager = true;
    const handler = createFormsHandler({
        service, tenant: request => request.headers.get("x-tenant") ?? "one", authorize: () => manager
    });
    const send = async (path: string, init?: RequestInit) => (await handler(new Request(new URL(path, "http://host.test"), init)))!;
    const client = new FormClient((input, init) => send(String(input), init));
    return { service, available, handler, send, client, setManager: (value: boolean) => { manager = value; } };
}

const post = (body: unknown): RequestInit => ({ method: "POST", body: typeof body === "string" ? body : JSON.stringify(body) });

test("dependent options load as answers arrive, and a submission records its version", async () => {
    const { client, service } = await setup();
    const session = new FormSession(client, "signup");
    await session.load();
    const [group, place, time] = session.form!.fields as [FormField, FormField, FormField];
    assert.deepEqual([group, place, time].map(field => session.isEnabled(field)), [true, false, false]);
    await session.setAnswer("group", "a");
    assert.deepEqual(session.optionsFor(place).map(option => option.value), ["north", "south"]);
    assert.equal(session.isEnabled(time), false);
    await session.setAnswer("place", "south");
    await session.setAnswer("time", "10");
    await session.setAnswer("group", "b");
    assert.deepEqual(session.answers, { group: "b" });
    assert.equal(await session.submit(), undefined);
    assert.equal(session.errorFor(place), "Place is required.");
    await session.setAnswer("place", "north");
    await session.setAnswer("time", "11");
    const id = await session.submit();
    const [submission] = await service.submissions("one", "signup");
    assert.equal(submission?.id, id);
    assert.equal(submission?.version, 1);
    assert.deepEqual(submission?.answers, { group: "b", place: "north", time: "11" });
});

test("an option that ran out is rejected by the server and withdrawn from the form", async () => {
    const { client, available } = await setup();
    const session = new FormSession(client, "signup");
    await session.load();
    await session.setAnswer("group", "a");
    await session.setAnswer("place", "south");
    await session.setAnswer("time", "10");
    available.splice(1, 1);
    assert.equal(await session.submit(), undefined);
    assert.deepEqual(session.answers, { group: "a" });
    assert.deepEqual(session.optionsFor(session.form!.fields[1]!).map(option => option.value), ["north"]);
});

test("a slow reply for an old answer cannot replace newer options", async () => {
    const waiting: Array<() => void> = [];
    const { client } = await setup();
    const options = client.options.bind(client);
    client.options = async (formId, fieldId, answers) => {
        if (answers.group === "a") await new Promise<void>(resolve => waiting.push(resolve));
        return options(formId, fieldId, answers);
    };
    const session = new FormSession(client, "signup");
    await session.load();
    const slow = session.setAnswer("group", "a");
    assert.equal(session.isLoading(session.form!.fields[1]!), true);
    await session.setAnswer("group", "b");
    waiting.forEach(resolve => resolve());
    await slow;
    assert.deepEqual(session.optionsFor(session.form!.fields[1]!).map(option => option.value), ["north"]);
});

test("editing adds a version, keeps the old one and moves open forms forward", async () => {
    const { client, service } = await setup();
    const filling = new FormSession(client, "signup");
    await filling.load();
    await filling.setAnswer("group", "b");
    await filling.setAnswer("place", "north");
    await filling.setAnswer("time", "11");

    const editor = new FormEditorSession(client, "signup");
    await editor.load();
    editor.remove("group");
    editor.move("time", -1);
    editor.update("time", { label: "Changed" });
    editor.add("select");
    assert.deepEqual(editor.fields, fields);
    editor.add("checkbox");
    assert.equal(editor.canMove(3, -1), false);
    assert.equal(await editor.save(), false);
    assert.equal(editor.errorFor(editor.fields[3]!), "Enter a label.");
    editor.update(editor.fields[3]!.id, { label: "I agree", required: true });
    assert.equal(await editor.save(), true);
    assert.equal(editor.form?.version, 2);
    assert.deepEqual(await service.versions("one", "signup"), [1, 2]);
    assert.equal((await client.find("signup", 1))?.fields.length, 3);

    assert.equal(await filling.submit(), undefined);
    assert.equal(filling.form?.version, 2);
    assert.deepEqual(filling.answers, { group: "b", place: "north", time: "11" });
    await filling.setAnswer(filling.form!.fields[3]!.id, true);
    assert.ok(await filling.submit());
});

test("only one of two concurrent editors saves", async () => {
    const { service } = await setup();
    const note: FormField = { id: "note", type: "longText", label: "Note" };
    const results = await Promise.all([1, 2].map(() => service.edit("one", "signup", 1, [...fields, note])));
    assert.deepEqual(results.map(result => result.status).sort(), ["saved", "versionChanged"]);
});

test("the application can change its own locked fields, and unknown option sources are refused", async () => {
    const { service } = await setup();
    const changed = [{ ...fields[0]!, label: "Team" }, ...fields.slice(1)];
    assert.equal((await service.edit("one", "signup", 1, changed)).status, "invalid");
    assert.equal((await service.publish("one", "signup", 1, changed)).status, "saved");
    const unknown = [{ ...fields[0]!, options: undefined, optionsFrom: { source: "toString", dependsOn: [] } }] as FormField[];
    const result = await service.create("one", { id: "other", title: "Other", fields: unknown });
    assert.deepEqual(result.status === "invalid" && result.errors.map(error => error.code), ["source"]);
});

test("the handler enforces locks, permissions, tenants and request shape", async () => {
    const { send, handler, setManager } = await setup();
    const unlocked = fields.map(field => ({ ...field, locked: false, pinned: false }));
    const forged = await send("/api/forms/signup/versions", post({ baseVersion: 1, fields: unlocked }));
    assert.equal(forged.status, 422);
    assert.equal((await send("/api/forms/signup/versions", post({ baseVersion: 1, fields: [{}] }))).status, 422);
    assert.equal((await send("/api/forms/signup/versions", post({ baseVersion: 9, fields }))).status, 409);
    assert.equal((await send("/api/forms/signup/submissions", post({ version: 2, answers: {} }))).status, 409);
    for (const body of ["{", "[]", "{}", `{"baseVersion":"1","fields":[]}`, `{"baseVersion":1,"fields":[null]}`, `{"baseVersion":1,"fields":[{"id":null}]}`])
        assert.equal((await send("/api/forms/signup/versions", post(body))).status, 400, body);
    assert.equal((await send("/api/forms/signup/options/place", post({}))).status, 400);
    assert.equal((await send("/api/forms/signup/options/group", post({ answers: {} }))).status, 404);
    assert.deepEqual(await (await send("/api/forms/signup/options/time", post({ answers: { place: "north" } }))).json(), []);
    assert.equal((await send("/api/forms/signup", { headers: { "x-tenant": "two" } })).status, 404);
    setManager(false);
    assert.equal((await send("/api/forms/signup")).status, 200);
    for (const [path, init] of [["versions", post({ baseVersion: 1, fields })], ["versions"], ["versions/1"], ["submissions"]] as const)
        assert.equal((await send(`/api/forms/signup/${path}`, init)).status, 403);
    assert.equal(await handler(new Request("http://host.test/api/other")), undefined);
});
