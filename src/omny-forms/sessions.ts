import { answerOf, canMove, canRemove, changeAnswer, enabledFields, optionsReady, validateAnswers, validateEdit } from "./rules.ts";
import type { Answers, AnswerValue, FormDefinition, FormError, FormField, FormOption } from "./model.ts";
import type { FormClient } from "./client.ts";

const unavailable = "The form could not be reached. Try again.";

/** The state behind a form that someone is filling in. UI components only render it. */
export class FormSession {
    form: FormDefinition | undefined;
    answers: Answers = {};
    errors: readonly FormError[] = [];
    status: "loading" | "missing" | "ready" | "sending" | "sent" = "loading";
    message = "";

    private readonly client: FormClient;
    private readonly formId: string;
    private readonly changed: () => void;
    private readonly options = new Map<string, { key: string; items?: FormOption[] }>();
    private attempted = false;

    constructor(client: FormClient, formId: string, changed: () => void = () => { }) {
        this.client = client;
        this.formId = formId;
        this.changed = changed;
    }

    async load(): Promise<void> {
        try {
            this.form = await this.client.find(this.formId);
            this.status = this.form ? "ready" : "missing";
            this.message = "";
        } catch {
            this.message = unavailable;
        }
        this.changed();
        await this.loadOptions();
    }

    isEnabled(field: FormField): boolean {
        if (!this.form || this.status === "sending" || !enabledFields(this.form, this.answers).has(field.id)) return false;
        return !field.optionsFrom || this.optionsFor(field).length > 0;
    }

    isLoading(field: FormField): boolean {
        const entry = this.options.get(field.id);
        return entry !== undefined && entry.items === undefined;
    }

    optionsFor(field: FormField): readonly FormOption[] {
        return field.options ?? this.options.get(field.id)?.items ?? [];
    }

    errorFor(field: FormField): string | undefined {
        return this.errors.find(error => error.fieldId === field.id)?.message;
    }

    async setAnswer(fieldId: string, value: AnswerValue | undefined): Promise<void> {
        if (!this.form || this.status !== "ready") return;
        this.answers = changeAnswer(this.form, this.answers, fieldId, value);
        if (this.attempted) this.validate();
        this.changed();
        await this.loadOptions();
    }

    async submit(): Promise<string | undefined> {
        if (!this.form || this.status !== "ready") return undefined;
        this.attempted = true;
        this.message = "";
        if (!this.validate()) {
            this.changed();
            return undefined;
        }
        this.status = "sending";
        this.changed();
        try {
            const result = await this.client.submit(this.formId, this.form.version, this.answers);
            if (result.status === "accepted") {
                this.status = "sent";
                this.changed();
                return result.id;
            }
            this.status = "ready";
            if (result.status === "invalid") {
                this.errors = result.errors;
                this.message = "Check the highlighted answers.";
            } else {
                await this.refresh();
            }
            // Options may have run out since they were loaded.
            this.options.clear();
            this.changed();
            await this.loadOptions();
        } catch {
            this.status = "ready";
            this.message = unavailable;
            this.changed();
        }
        return undefined;
    }

    /** Moves to the newest version and keeps the answers that still apply. */
    private async refresh(): Promise<void> {
        const previous = this.form!;
        this.form = await this.client.find(this.formId);
        if (!this.form) {
            this.status = "missing";
            return;
        }
        const kept = this.form.fields.filter(field =>
            previous.fields.some(item => item.id === field.id && item.type === field.type));
        const answers = this.answers;
        this.answers = {};
        for (const field of kept) this.answers = changeAnswer(this.form, this.answers, field.id, answerOf(answers, field.id));
        this.errors = [];
        this.attempted = false;
        this.message = "This form has been updated. Check your answers, then submit again.";
    }

    private validate(): boolean {
        const options = Object.fromEntries(this.form!.fields.map(field => [field.id, this.optionsFor(field)]));
        this.errors = validateAnswers(this.form!, this.answers, options);
        return this.errors.length === 0;
    }

    private async loadOptions(): Promise<void> {
        const form = this.form;
        if (!form) return;
        await Promise.all(form.fields.filter(field => field.optionsFrom).map(async field => {
            if (!optionsReady(form, field, this.answers)) {
                this.options.delete(field.id);
                return;
            }
            const needed = Object.fromEntries(field.optionsFrom!.dependsOn.map(id => [id, answerOf(this.answers, id)!]));
            const entry: { key: string; items?: FormOption[] } = { key: JSON.stringify(needed) };
            if (this.options.get(field.id)?.key === entry.key) return;
            this.options.set(field.id, entry);
            this.changed();
            try {
                const items = await this.client.options(form.id, field.id, needed);
                // A newer answer may have replaced this request.
                if (this.options.get(field.id) !== entry) return;
                entry.items = items;
            } catch {
                if (this.options.get(field.id) !== entry) return;
                this.options.delete(field.id);
                this.message = unavailable;
            }
            const answer = answerOf(this.answers, field.id);
            const withdrawn = entry.items && answer !== undefined && !entry.items.some(option => option.value === answer);
            if (withdrawn) this.answers = changeAnswer(form, this.answers, field.id, undefined);
            this.changed();
            if (withdrawn) await this.loadOptions();
        }));
    }
}

/** Reads one option per line. An option whose label is unchanged keeps its value. */
export function readOptionLines(text: string, current: readonly FormOption[] = []): FormOption[] {
    return text.split("\n").map(line => line.trim()).filter(line => line !== "")
        .map(label => current.find(option => option.label === label) ?? { value: label, label });
}

/** The state behind the form editor. The server repeats every check made here. */
export class FormEditorSession {
    form: FormDefinition | undefined;
    fields: readonly FormField[] = [];
    errors: readonly FormError[] = [];
    status: "loading" | "missing" | "ready" | "saving" = "loading";
    message = "";

    private readonly client: FormClient;
    private readonly formId: string;
    private readonly changed: () => void;

    constructor(client: FormClient, formId: string, changed: () => void = () => { }) {
        this.client = client;
        this.formId = formId;
        this.changed = changed;
    }

    async load(): Promise<void> {
        try {
            this.open(await this.client.find(this.formId));
            this.message = "";
        } catch {
            this.message = unavailable;
        }
        this.changed();
    }

    errorFor(field: FormField): string | undefined {
        return this.errors.find(error => error.fieldId === field.id)?.message;
    }

    canMove(index: number, offset: number): boolean {
        return canMove(this.fields, index, offset);
    }

    add(type: string): void {
        if (!this.form?.editorFieldTypes.includes(type)) return;
        const id = "field_" + Array.from(crypto.getRandomValues(new Uint8Array(8)), byte => byte.toString(16).padStart(2, "0")).join("");
        const field: FormField = { id, type, label: "" };
        if (type === "content") field.text = "";
        if (type === "select") field.options = [];
        this.set([...this.fields, field]);
    }

    update(fieldId: string, change: Partial<Pick<FormField, "label" | "help" | "text" | "required" | "options" | "enabledWhen">>): void {
        this.set(this.fields.map(field => field.id === fieldId && !field.locked ? { ...field, ...change } : field));
    }

    remove(fieldId: string): void {
        this.set(this.fields.filter(field => field.id !== fieldId || !canRemove(field)));
    }

    move(fieldId: string, offset: number): void {
        const index = this.fields.findIndex(field => field.id === fieldId);
        if (!this.canMove(index, offset)) return;
        const next = [...this.fields];
        [next[index], next[index + offset]] = [next[index + offset]!, next[index]!];
        this.set(next);
    }

    async save(): Promise<boolean> {
        if (!this.form || this.status !== "ready") return false;
        this.message = "";
        this.errors = validateEdit(this.form, this.fields);
        if (this.errors.length) {
            this.message = "Fix the highlighted fields, then save again.";
            this.changed();
            return false;
        }
        this.status = "saving";
        this.changed();
        let saved = false;
        try {
            const result = await this.client.save(this.formId, this.form.version, [...this.fields]);
            this.status = "ready";
            if (result.status === "saved") {
                this.open(result.form);
                this.message = `Saved as version ${result.form.version}.`;
                saved = true;
            } else if (result.status === "invalid") {
                this.errors = result.errors;
                this.message = "Fix the highlighted fields, then save again.";
            } else {
                this.message = "Someone else saved a newer version. Reload to see it; your changes here are not saved.";
            }
        } catch {
            this.status = "ready";
            this.message = unavailable;
        }
        this.changed();
        return saved;
    }

    private open(form: FormDefinition | undefined): void {
        this.form = form;
        this.fields = form?.fields ?? [];
        this.errors = [];
        this.status = form ? "ready" : "missing";
    }

    private set(fields: readonly FormField[]): void {
        if (this.status !== "ready") return;
        this.fields = fields;
        this.message = "";
        this.changed();
    }
}
