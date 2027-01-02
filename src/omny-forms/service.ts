import { answerOf, enabledFields, isAnswered, optionsReady, validateAnswers, validateEdit, validateFields } from "./rules.ts";
import { fieldTypes, readAnswers, readFields } from "./model.ts";
import type { Answers, FormDefinition, FormError, FormField, FormOption, FormSubmission } from "./model.ts";

/**
 * Persistence supplied by the application. Versions are immutable. addVersion must be atomic: it returns false when
 * that version already exists, which is what stops two editors from overwriting each other.
 */
export interface FormStore {
    find(tenantId: string, formId: string, version?: number): Promise<FormDefinition | undefined>;
    versions(tenantId: string, formId: string): Promise<number[]>;
    addVersion(tenantId: string, form: FormDefinition): Promise<boolean>;
    addSubmission(tenantId: string, submission: FormSubmission): Promise<void>;
    submissions(tenantId: string, formId: string): Promise<FormSubmission[]>;
}

/** Keeps forms in memory, for tests and samples. */
export class MemoryFormStore implements FormStore {
    private readonly forms = new Map<string, FormDefinition[]>();
    private readonly received = new Map<string, FormSubmission[]>();

    async find(tenantId: string, formId: string, version?: number) {
        const versions = this.forms.get(key(tenantId, formId)) ?? [];
        return structuredClone(version === undefined ? versions.at(-1) : versions[version - 1]);
    }

    async versions(tenantId: string, formId: string) {
        return (this.forms.get(key(tenantId, formId)) ?? []).map(form => form.version);
    }

    async addVersion(tenantId: string, form: FormDefinition) {
        const versions = this.forms.get(key(tenantId, form.id)) ?? [];
        if (form.version !== versions.length + 1) return false;
        this.forms.set(key(tenantId, form.id), [...versions, structuredClone(form)]);
        return true;
    }

    async addSubmission(tenantId: string, submission: FormSubmission) {
        const id = key(tenantId, submission.formId);
        this.received.set(id, [...this.received.get(id) ?? [], structuredClone(submission)]);
    }

    async submissions(tenantId: string, formId: string) {
        return structuredClone(this.received.get(key(tenantId, formId)) ?? []);
    }
}

const key = (tenantId: string, formId: string) => JSON.stringify([tenantId, formId]);

export type FormOptionRequest = { tenantId: string; formId: string; fieldId: string; answers: Answers };
export type FormOptionSource = (request: FormOptionRequest) => readonly FormOption[] | Promise<readonly FormOption[]>;

export type NewForm = { id: string; title: string; fields: FormField[]; editorFieldTypes?: string[] };
export type FormChange =
    | { status: "saved"; form: FormDefinition }
    | { status: "invalid"; errors: FormError[] }
    | { status: "versionChanged" }
    | { status: "notFound" };
export type FormSubmitResult =
    | { status: "accepted"; submission: FormSubmission }
    | { status: "invalid"; errors: FormError[] }
    | { status: "versionChanged" }
    | { status: "notFound" };

/** Versions forms, resolves application options and validates submissions. Callers authorize access first. */
export class FormService {
    private readonly store: FormStore;
    private readonly sources: Readonly<Record<string, FormOptionSource>>;

    constructor(store: FormStore, sources: Readonly<Record<string, FormOptionSource>> = {}) {
        this.store = store;
        this.sources = sources;
    }

    find(tenantId: string, formId: string, version?: number): Promise<FormDefinition | undefined> {
        return this.store.find(tenantId, formId, version);
    }

    versions(tenantId: string, formId: string): Promise<number[]> {
        return this.store.versions(tenantId, formId);
    }

    submissions(tenantId: string, formId: string): Promise<FormSubmission[]> {
        return this.store.submissions(tenantId, formId);
    }

    /** Creates version 1. The application decides which fields are locked or pinned. */
    async create(tenantId: string, form: NewForm): Promise<FormChange> {
        const editorFieldTypes = form.editorFieldTypes ?? [];
        const errors = this.validate(form.fields);
        if (!form.id.trim() || !form.title.trim())
            errors.unshift({ fieldId: "", code: "form", message: "A form needs an ID and a title." });
        if (editorFieldTypes.some(type => !(fieldTypes as readonly string[]).includes(type)))
            errors.unshift({ fieldId: "", code: "form", message: "The form allows an unknown field type." });
        return this.save(tenantId, {
            id: form.id, version: 1, title: form.title, editorFieldTypes, fields: readFields(form.fields)
        }, errors);
    }

    /** Saves an editor's fields as the next version, after enforcing what the application locked. */
    async edit(tenantId: string, formId: string, baseVersion: number, fields: FormField[]): Promise<FormChange> {
        return this.revise(tenantId, formId, baseVersion, fields, current => validateEdit(current, fields));
    }

    /** Saves the application's own change as the next version. This can change locked fields. */
    async publish(tenantId: string, formId: string, baseVersion: number, fields: FormField[]): Promise<FormChange> {
        return this.revise(tenantId, formId, baseVersion, fields, () => this.validate(fields));
    }

    /** Returns undefined when the form has no such field. Returns no options until the fields it depends on are answered. */
    async options(tenantId: string, formId: string, fieldId: string, answers: Answers): Promise<readonly FormOption[] | undefined> {
        const form = await this.store.find(tenantId, formId);
        const field = form?.fields.find(item => item.id === fieldId && item.optionsFrom);
        return form && field ? this.resolve(tenantId, form, field, answers) : undefined;
    }

    async submit(tenantId: string, formId: string, version: number, answers: Answers): Promise<FormSubmitResult> {
        const form = await this.store.find(tenantId, formId);
        if (!form) return { status: "notFound" };
        if (form.version !== version) return { status: "versionChanged" };
        const given = readAnswers(answers);
        const options: Record<string, readonly FormOption[]> = {};
        for (const field of form.fields)
            if (field.optionsFrom && isAnswered(answerOf(given, field.id)))
                options[field.id] = await this.resolve(tenantId, form, field, given);
        const errors = validateAnswers(form, given, options);
        if (errors.length) return { status: "invalid", errors };
        const enabled = enabledFields(form, given);
        const submission: FormSubmission = {
            id: crypto.randomUUID(), formId, version, submittedAt: new Date().toISOString(),
            answers: Object.fromEntries(Object.entries(given).filter(([id, value]) => enabled.has(id) && value !== ""))
        };
        await this.store.addSubmission(tenantId, submission);
        return { status: "accepted", submission };
    }

    private async resolve(tenantId: string, form: FormDefinition, field: FormField, answers: Answers) {
        if (!optionsReady(form, field, answers)) return [];
        const { source, dependsOn } = field.optionsFrom!;
        const handler = Object.hasOwn(this.sources, source) ? this.sources[source] : undefined;
        if (!handler) throw new Error(`No option source is registered as ${source}`);
        return handler({
            tenantId, formId: form.id, fieldId: field.id,
            answers: Object.fromEntries(dependsOn.map(id => [id, answerOf(answers, id)!]))
        });
    }

    private async revise(tenantId: string, formId: string, baseVersion: number, fields: FormField[],
        check: (current: FormDefinition) => FormError[]): Promise<FormChange> {
        const current = await this.store.find(tenantId, formId);
        if (!current) return { status: "notFound" };
        if (current.version !== baseVersion) return { status: "versionChanged" };
        return this.save(tenantId, { ...current, version: baseVersion + 1, fields: readFields(fields) }, check(current));
    }

    private validate(fields: readonly FormField[]): FormError[] {
        const unknown = fields.filter(field => field.optionsFrom && !Object.hasOwn(this.sources, field.optionsFrom.source));
        return [...validateFields(fields), ...unknown.map(field => ({
            fieldId: field.id, code: "source", message: `No option source is registered as ${field.optionsFrom!.source}.`
        }))];
    }

    private async save(tenantId: string, form: FormDefinition, errors: FormError[]): Promise<FormChange> {
        if (errors.length) return { status: "invalid", errors };
        return await this.store.addVersion(tenantId, form) ? { status: "saved", form } : { status: "versionChanged" };
    }
}
