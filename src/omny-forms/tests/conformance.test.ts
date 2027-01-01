import { strict as assert } from "node:assert";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { changeAnswer, enabledFields, readAnswers, readFields, validateAnswers, validateEdit, validateFields } from "../index.ts";
import type { FormError } from "../index.ts";

// tests/Omny.Core.Forms.Tests runs the same file through the C# rules.
const cases = JSON.parse(readFileSync(new URL("../../../tests/forms/conformance.json", import.meta.url), "utf8"));
const rows = (errors: FormError[]) => errors.map(error => [error.fieldId, error.code, error.message]);

for (const item of cases.answers) {
    test(`answers: ${item.name}`, () => {
        const form = { fields: readFields(item.fields) };
        const answers = readAnswers(item.answers);
        assert.deepEqual([...enabledFields(form, answers)], item.enabled);
        assert.deepEqual(rows(validateAnswers(form, answers, item.options)), item.errors);
    });
}

for (const item of cases.changes) {
    test(`change: ${item.name}`, () => {
        const form = { fields: readFields(item.fields) };
        assert.deepEqual(changeAnswer(form, readAnswers(item.answers), item.field, item.value ?? undefined), item.result);
    });
}

for (const item of cases.definitions)
    test(`definition: ${item.name}`, () => assert.deepEqual(rows(validateFields(readFields(item.fields))), item.errors));

for (const item of cases.edits) {
    test(`edit: ${item.name}`, () => {
        const current = { id: "f", version: 1, title: "F", editorFieldTypes: item.editorFieldTypes, fields: readFields(item.current) };
        assert.deepEqual(rows(validateEdit(current, readFields(item.proposed))), item.errors);
    });
}
