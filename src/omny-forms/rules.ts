import { fieldTypes, sameField } from "./model.ts";
import type { Answers, AnswerValue, Condition, FormDefinition, FormError, FormField, FormOption } from "./model.ts";

// Keep behavior, order and messages in step with FormRules.cs; tests/forms/conformance.json checks both.

export const formLimits = { fields: 200, label: 500, text: 10_000, shortText: 200, longText: 4_000, conditionDepth: 5 } as const;

type FieldSource = Pick<FormDefinition, "fields">;
type OptionsByField = Readonly<Record<string, readonly FormOption[]>>;

const error = (fieldId: string, code: string, message: string): FormError => ({ fieldId, code, message });
const isText = (field: FormField) => field.type === "shortText" || field.type === "longText";
const nameOf = (field: FormField) => isBlank(field.label) ? field.id : field.label;

function isBlank(value: string | undefined): boolean {
    return value === undefined || value.trim() === "";
}

export function answerOf(answers: Answers, fieldId: string): AnswerValue | undefined {
    return Object.hasOwn(answers, fieldId) ? answers[fieldId] : undefined;
}

export function isAnswered(value: AnswerValue | undefined): boolean {
    return value === true || (typeof value === "string" && !isBlank(value));
}

export function maxLengthOf(field: FormField): number {
    return field.maxLength ?? (field.type === "longText" ? formLimits.longText : formLimits.shortText);
}

function isTrue(condition: Condition, answers: Answers): boolean {
    if (condition.all) return condition.all.every(item => isTrue(item, answers));
    if (condition.any) return condition.any.some(item => isTrue(item, answers));
    const value = answerOf(answers, condition.field ?? "");
    switch (condition.op) {
        case "answered": return isAnswered(value);
        case "equals": return value === condition.value;
        case "notEquals": return isAnswered(value) && value !== condition.value;
        default: return false;
    }
}

/** Conditions ignore answers that are disabled or have the wrong type, and treat an untouched checkbox as unchecked. */
function evaluate(form: FieldSource, answers: Answers): { enabled: Set<string>; effective: Answers } {
    const enabled = new Set<string>();
    const effective: Answers = {};
    for (const field of form.fields) {
        if (field.type === "content" || (field.enabledWhen && !isTrue(field.enabledWhen, effective))) continue;
        enabled.add(field.id);
        const value = answerOf(answers, field.id);
        if (value !== undefined && hasExpectedType(field, value)) effective[field.id] = value;
        else if (field.type === "checkbox") effective[field.id] = false;
    }
    return { enabled, effective };
}

function hasExpectedType(field: FormField, value: AnswerValue): boolean {
    return typeof value === (field.type === "checkbox" ? "boolean" : "string");
}

/** Returns the IDs of fields that accept an answer. */
export function enabledFields(form: FieldSource, answers: Answers): Set<string> {
    return evaluate(form, answers).enabled;
}

/** Whether the application can supply this field's options yet. */
export function optionsReady(form: FieldSource, field: FormField, answers: Answers): boolean {
    const { enabled, effective } = evaluate(form, answers);
    return field.optionsFrom !== undefined && enabled.has(field.id)
        && field.optionsFrom.dependsOn.every(id => isAnswered(answerOf(effective, id)));
}

/** Sets one answer, then clears answers that depended on the old value or belong to a field that is now disabled. */
export function changeAnswer(form: FieldSource, answers: Answers, fieldId: string, value: AnswerValue | undefined): Answers {
    if (answerOf(answers, fieldId) === value) return answers;
    const next: Answers = { ...answers };
    delete next[fieldId];
    if (value !== undefined) next[fieldId] = value;
    const changed = new Set([fieldId]);
    for (const field of form.fields) {
        if (field.optionsFrom?.dependsOn.some(id => changed.has(id))) {
            delete next[field.id];
            changed.add(field.id);
        }
    }
    const enabled = enabledFields(form, next);
    return Object.fromEntries(Object.entries(next).filter(([id]) => enabled.has(id)));
}

/** Checks answers. Pass the current options of every field that uses optionsFrom. */
export function validateAnswers(form: FieldSource, answers: Answers, options: OptionsByField = {}): FormError[] {
    const errors: FormError[] = [];
    const enabled = enabledFields(form, answers);
    for (const field of form.fields) {
        if (field.type === "content") continue;
        const value = answerOf(answers, field.id);
        if (!enabled.has(field.id)) {
            if (value !== undefined && value !== "" && value !== false)
                errors.push(error(field.id, "disabled", `${field.label} is not available yet.`));
            continue;
        }
        if (value !== undefined && !hasExpectedType(field, value)) {
            errors.push(error(field.id, "type", `${field.label} has an unexpected value.`));
            continue;
        }
        if (isText(field) && typeof value === "string" && value.length > maxLengthOf(field)) {
            errors.push(error(field.id, "maxLength", `${field.label} must be ${maxLengthOf(field)} characters or fewer.`));
            continue;
        }
        if (!isAnswered(value)) {
            if (field.required)
                errors.push(error(field.id, "required", field.type === "checkbox"
                    ? `Check "${field.label}" to continue.` : `${field.label} is required.`));
            continue;
        }
        if (isText(field) && (value as string).length < (field.minLength ?? 0))
            errors.push(error(field.id, "minLength", `${field.label} must be at least ${field.minLength} characters.`));
        if (field.type === "select") {
            const available = field.options ?? (Object.hasOwn(options, field.id) ? options[field.id] : undefined) ?? [];
            if (!available.some(option => option.value === value))
                errors.push(error(field.id, "option", `Choose an available option for ${field.label}.`));
        }
    }
    const inputs = new Set(form.fields.filter(field => field.type !== "content").map(field => field.id));
    for (const id of Object.keys(answers).sort())
        if (!inputs.has(id)) errors.push(error(id, "unknownField", "This form does not have that field."));
    return errors;
}

/** Checks that a set of fields makes a usable form. */
export function validateFields(fields: readonly FormField[]): FormError[] {
    const errors: FormError[] = [];
    if (fields.length > formLimits.fields)
        return [error("", "count", `A form can have at most ${formLimits.fields} fields.`)];
    const ids = new Set<string>();
    const earlier = new Map<string, FormField>();
    for (const field of fields) {
        const add = (code: string, message: string) => errors.push(error(field.id, code, message));
        const name = nameOf(field);
        if (!/^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(field.id)) add("id", "A field ID is not valid.");
        else if (ids.has(field.id)) add("duplicate", `The field ID ${field.id} is used more than once.`);
        ids.add(field.id);
        if (!(fieldTypes as readonly string[]).includes(field.type)) {
            add("type", `${name} has an unknown type.`);
            continue;
        }
        const content = field.type === "content";
        if (content && isBlank(field.text)) add("text", "Enter the text to show.");
        if (!content && isBlank(field.label)) add("label", "Enter a label.");
        if (field.label.length > formLimits.label || (field.help ?? "").length > formLimits.label
            || (field.text ?? "").length > formLimits.text)
            add("length", `${field.id} has text that is too long.`);
        if (content && field.required) add("required", "Read-only text cannot be required.");
        if (!validOptions(field)) add("options", `${name} needs at least one option, and each needs its own value and label.`);
        if (!validLengths(field)) add("limits", `${name} has character limits that are not valid.`);
        if (field.enabledWhen && (content || !validCondition(field.enabledWhen, earlier, 1)))
            add("condition", `${name} has a condition that is not valid. It can only use fields above it.`);
        if (field.optionsFrom?.dependsOn.some(id => !earlier.has(id)))
            add("dependsOn", `${name} depends on a field that is not above it.`);
        if (!content) earlier.set(field.id, field);
    }
    return errors;
}

function validOptions(field: FormField): boolean {
    if (field.type !== "select") return !field.options && !field.optionsFrom;
    if (field.optionsFrom) return !field.options && !isBlank(field.optionsFrom.source);
    return field.options !== undefined && field.options.length > 0
        && field.options.every(option => !isBlank(option.value) && !isBlank(option.label))
        && new Set(field.options.map(option => option.value)).size === field.options.length;
}

function validLengths(field: FormField): boolean {
    if (!isText(field)) return field.minLength === undefined && field.maxLength === undefined;
    const maximum = maxLengthOf(field);
    return maximum >= 1 && maximum <= formLimits.text && (field.minLength ?? 0) >= 0 && (field.minLength ?? 0) <= maximum;
}

function validCondition(condition: Condition, earlier: ReadonlyMap<string, FormField>, depth: number): boolean {
    if (depth > formLimits.conditionDepth) return false;
    const group = condition.all ?? condition.any;
    if (group) {
        return !(condition.all && condition.any) && condition.field === undefined && condition.op === undefined
            && condition.value === undefined && group.length > 0
            && group.every(item => validCondition(item, earlier, depth + 1));
    }
    const field = earlier.get(condition.field ?? "");
    if (!field) return false;
    if (condition.op === "answered") return condition.value === undefined;
    return (condition.op === "equals" || (condition.op === "notEquals" && field.type !== "checkbox"))
        && typeof condition.value === (field.type === "checkbox" ? "boolean" : "string");
}

/** Checks an editor's fields against the stored form. Never trust the locks that a browser sends back. */
export function validateEdit(current: FormDefinition, proposed: readonly FormField[]): FormError[] {
    const errors: FormError[] = [];
    const existing = new Map(current.fields.map(field => [field.id, field]));
    current.fields.forEach((field, index) => {
        const position = proposed.findIndex(item => item.id === field.id);
        const next = proposed[position];
        const name = nameOf(field);
        if (!next) {
            if (field.locked || field.pinned) errors.push(error(field.id, "locked", `${name} cannot be removed.`));
            return;
        }
        if (field.locked ? !sameField(field, next) : !sameManagedSettings(field, next))
            errors.push(error(field.id, "locked", `${name} has settings that cannot be changed.`));
        if (field.pinned && position !== index) errors.push(error(field.id, "pinned", `${name} cannot be moved.`));
    });
    for (const field of proposed) {
        if (existing.has(field.id)) continue;
        if (!current.editorFieldTypes.includes(field.type))
            errors.push(error(field.id, "notAllowed", `${nameOf(field)} has a type that cannot be added to this form.`));
        if (field.locked || field.pinned || field.optionsFrom)
            errors.push(error(field.id, "locked", `${nameOf(field)} uses settings that only the application can set.`));
    }
    return [...errors, ...validateFields(proposed)];
}

function sameManagedSettings(left: FormField, right: FormField): boolean {
    return left.type === right.type && !right.locked && Boolean(left.pinned) === Boolean(right.pinned)
        && JSON.stringify(left.optionsFrom) === JSON.stringify(right.optionsFrom);
}

export const canRemove = (field: FormField): boolean => !field.locked && !field.pinned;

/** Whether an editor can swap the field at index with its neighbor; offset is -1 or 1. */
export function canMove(fields: readonly FormField[], index: number, offset: number): boolean {
    const field = fields[index];
    const neighbor = fields[index + offset];
    return field !== undefined && neighbor !== undefined && !field.pinned && !neighbor.pinned;
}
