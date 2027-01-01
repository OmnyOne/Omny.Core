/** The JSON contract shared with Omny.Core.Forms (C#). Change both sides and tests/forms/conformance.json together. */
export const fieldTypes = ["shortText", "longText", "checkbox", "select", "content"] as const;
export type FieldType = typeof fieldTypes[number];

export type FormOption = { value: string; label: string };

/** Options supplied by the application at run time, based on the answers to earlier fields. */
export type OptionsFrom = { source: string; dependsOn: string[] };

export type Condition = {
    field?: string;
    op?: string;
    value?: string | boolean;
    all?: Condition[];
    any?: Condition[];
};

export type FormField = {
    id: string;
    /** One of fieldTypes. Kept as a string so that an unknown type is a reported error, not a parse failure. */
    type: string;
    label: string;
    help?: string;
    /** The read-only text of a content field. */
    text?: string;
    required?: boolean;
    minLength?: number;
    maxLength?: number;
    options?: FormOption[];
    optionsFrom?: OptionsFrom;
    /** The field stays disabled, and accepts no answer, until this is true. */
    enabledWhen?: Condition;
    /** Set by the application: editors cannot change or remove the field. */
    locked?: boolean;
    /** Set by the application: editors cannot move or remove the field, or place anything before it. */
    pinned?: boolean;
};

export type FormDefinition = {
    id: string;
    version: number;
    title: string;
    /** The field types that editors may add. */
    editorFieldTypes: string[];
    fields: FormField[];
};

export type AnswerValue = string | boolean;
export type Answers = Record<string, AnswerValue>;
export type FormError = { fieldId: string; code: string; message: string };
export type FormSubmission = { id: string; formId: string; version: number; submittedAt: string; answers: Answers };

/** The JSON does not have the shape of the contract. */
export class FormFormatError extends Error { }

type Json = Record<string, unknown>;

export function readObject(value: unknown): Json {
    if (typeof value !== "object" || value === null || Array.isArray(value)) throw new FormFormatError("Expected an object");
    return value as Json;
}

function own(source: Json, name: string): unknown {
    return Object.hasOwn(source, name) ? source[name] : undefined;
}

function text(source: Json, name: string): string {
    const value = own(source, name);
    if (value === undefined) return "";
    if (typeof value !== "string") throw new FormFormatError(`${name} must be text`);
    return value;
}

function optional<T>(source: Json, name: string, read: (value: unknown) => T): T | undefined {
    const value = own(source, name);
    return value === undefined || value === null ? undefined : read(value);
}

function asText(value: unknown): string {
    if (typeof value !== "string") throw new FormFormatError("Expected text");
    return value;
}

export function readInteger(value: unknown): number {
    if (typeof value !== "number" || !Number.isInteger(value) || Math.abs(value) > 0x7fffffff)
        throw new FormFormatError("Expected a whole number");
    return value;
}

function flag(source: Json, name: string): true | undefined {
    const value = own(source, name);
    if (value !== undefined && typeof value !== "boolean") throw new FormFormatError(`${name} must be true or false`);
    return value || undefined;
}

function list<T>(value: unknown, read: (item: unknown) => T): T[] {
    if (!Array.isArray(value)) throw new FormFormatError("Expected a list");
    return value.map(read);
}

/** Removes undefined properties, so that equal fields have equal JSON. */
function compact<T extends object>(value: T): T {
    return Object.fromEntries(Object.entries(value).filter(([, item]) => item !== undefined)) as T;
}

function readCondition(value: unknown, depth = 0): Condition {
    if (depth > 20) throw new FormFormatError("Condition is nested too deeply");
    const source = readObject(value);
    const nested = (item: unknown) => readCondition(item, depth + 1);
    return compact({
        field: optional(source, "field", asText),
        op: optional(source, "op", asText),
        value: optional(source, "value", item => {
            if (typeof item !== "string" && typeof item !== "boolean") throw new FormFormatError("Invalid condition value");
            return item;
        }),
        all: optional(source, "all", items => list(items, nested)),
        any: optional(source, "any", items => list(items, nested))
    });
}

export function readOption(value: unknown): FormOption {
    const source = readObject(value);
    return { value: text(source, "value"), label: text(source, "label") };
}

/** Copies the known properties in contract order, and rejects values of the wrong type. */
export function readField(value: unknown): FormField {
    const source = readObject(value);
    return compact({
        id: text(source, "id"),
        type: text(source, "type"),
        label: text(source, "label"),
        help: optional(source, "help", asText),
        text: optional(source, "text", asText),
        required: flag(source, "required"),
        minLength: optional(source, "minLength", readInteger),
        maxLength: optional(source, "maxLength", readInteger),
        options: optional(source, "options", items => list(items, readOption)),
        optionsFrom: optional(source, "optionsFrom", item => {
            const from = readObject(item);
            return { source: text(from, "source"), dependsOn: list(own(from, "dependsOn") ?? [], asText) };
        }),
        enabledWhen: optional(source, "enabledWhen", item => readCondition(item)),
        locked: flag(source, "locked"),
        pinned: flag(source, "pinned")
    });
}

export function readFields(value: unknown): FormField[] {
    return list(value, readField);
}

export function readDefinition(value: unknown): FormDefinition {
    const source = readObject(value);
    return {
        id: text(source, "id"),
        version: readInteger(own(source, "version")),
        title: text(source, "title"),
        editorFieldTypes: list(own(source, "editorFieldTypes") ?? [], asText),
        fields: readFields(own(source, "fields"))
    };
}

/** Keeps answers of an unexpected type, so that validation can report the field. */
export function readAnswers(value: unknown): Answers {
    return Object.fromEntries(Object.entries(readObject(value)).filter(([, item]) => item !== null)) as Answers;
}

export function sameField(left: FormField, right: FormField): boolean {
    return JSON.stringify(readField(left)) === JSON.stringify(readField(right));
}
