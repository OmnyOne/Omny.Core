import { useEffect, useId, useReducer, useState } from "react";
import { answerOf, canRemove } from "./rules.ts";
import { FormEditorSession, FormSession, readOptionLines } from "./sessions.ts";
import type { FormClient } from "./client.ts";
import type { AnswerValue, Condition, FormField } from "./model.ts";

// OmnyForm.razor and OmnyFormEditor.razor render the same elements, names and classes.

export type OmnyFormProps = {
    client: FormClient;
    formId: string;
    submitLabel?: string;
    onSubmitted?: (submissionId: string) => void;
};

/** Shows the current version of a form and submits answers to it. */
export function OmnyForm({ client, formId, submitLabel = "Submit", onSubmitted }: OmnyFormProps) {
    const session = useSession((changed: () => void) => new FormSession(client, formId, changed), client, formId);
    const prefix = useId();
    if (!session || (session.status === "loading" && !session.message)) return <p className="omny-form-status">Loading…</p>;
    if (session.status === "missing") return <p className="omny-form-status">This form is not available.</p>;
    if (!session.form) return <p role="alert">{session.message}</p>;
    if (session.status === "sent") return <p role="status" className="omny-form-sent">Your answers have been sent.</p>;

    return <form className="omny-form" noValidate onSubmit={async event => {
        event.preventDefault();
        const id = await session.submit();
        if (id) onSubmitted?.(id);
    }}>
        <h2>{session.form.title}</h2>
        {session.form.fields.map(field =>
            <FieldInput key={field.id} session={session} field={field} id={`${prefix}-${field.id}`} />)}
        {session.message && <p role="alert">{session.message}</p>}
        <button type="submit" disabled={session.status === "sending"}>{submitLabel}</button>
    </form>;
}

function FieldInput({ session, field, id }: { session: FormSession; field: FormField; id: string }) {
    if (field.type === "content") {
        return <section className="omny-content">
            {field.label && <h3>{field.label}</h3>}
            <p>{field.text}</p>
        </section>;
    }
    const value = answerOf(session.answers, field.id);
    const message = session.errorFor(field);
    const common = {
        id,
        disabled: !session.isEnabled(field),
        "aria-required": field.required || undefined,
        "aria-invalid": message ? true : undefined,
        "aria-describedby": message || field.help ? `${id}-note` : undefined
    };
    const set = (next: AnswerValue | undefined) => void session.setAnswer(field.id, next);
    const text = { ...common, value: typeof value === "string" ? value : "" };
    return <div className={`omny-field omny-${field.type}`}>
        {field.type === "checkbox" &&
            <input {...common} type="checkbox" checked={value === true} onChange={event => set(event.target.checked)} />}
        <label htmlFor={id}>{field.label}{field.required && <span aria-hidden="true"> *</span>}</label>
        {field.type === "shortText" && <input {...text} type="text" onChange={event => set(event.target.value)} />}
        {field.type === "longText" && <textarea {...text} rows={4} onChange={event => set(event.target.value)} />}
        {field.type === "select" && <select {...text} onChange={event => set(event.target.value || undefined)}>
            <option value="">{session.isLoading(field) ? "Loading…" : "Choose…"}</option>
            {session.optionsFor(field).map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
        </select>}
        {(message || field.help) && <p id={`${id}-note`} className={message ? "omny-error" : "omny-help"}>{message ?? field.help}</p>}
    </div>;
}

const typeNames: Record<string, string> = {
    shortText: "Short text", longText: "Long text", checkbox: "Checkbox", select: "Dropdown", content: "Read-only text"
};

export type OmnyFormEditorProps = {
    client: FormClient;
    formId: string;
    onSaved?: (version: number) => void;
};

/** Edits the fields that the application left open, and saves them as a new version. */
export function OmnyFormEditor({ client, formId, onSaved }: OmnyFormEditorProps) {
    const session = useSession((changed: () => void) => new FormEditorSession(client, formId, changed), client, formId);
    if (!session || (session.status === "loading" && !session.message)) return <p className="omny-form-status">Loading…</p>;
    if (session.status === "missing") return <p className="omny-form-status">This form is not available.</p>;
    if (!session.form) return <p role="alert">{session.message}</p>;
    const form = session.form;

    return <div className="omny-editor">
        <h2>{form.title}</h2>
        <p className="omny-version">Version {form.version}</p>
        <ol>{session.fields.map((field, index) =>
            <EditorField key={field.id} session={session} field={field} index={index} />)}</ol>
        <div className="omny-add" role="group" aria-label="Add a field">
            {form.editorFieldTypes.map(type =>
                <button key={type} type="button" onClick={() => session.add(type)}>Add {typeNames[type]?.toLowerCase() ?? type}</button>)}
        </div>
        {session.message && <p role="status">{session.message}</p>}
        <button type="button" disabled={session.status === "saving"} onClick={async () => {
            if (await session.save()) onSaved?.(session.form!.version);
        }}>Save form</button>
    </div>;
}

function EditorField({ session, field, index }: { session: FormEditorSession; field: FormField; index: number }) {
    const id = useId();
    const name = field.label || typeNames[field.type] || field.type;
    const message = session.errorFor(field);
    const update = (change: Parameters<FormEditorSession["update"]>[1]) => session.update(field.id, change);
    return <li className={field.locked ? "omny-locked" : undefined} aria-label={name}>
        <header>
            <strong>{name}</strong> <span className="omny-type">{typeNames[field.type]}</span>
            {(field.locked || field.pinned) && <span className="omny-badge">{field.locked ? "Set by the application" : "Fixed position"}</span>}
        </header>
        {!field.locked && <div className="omny-settings">
            <label htmlFor={`${id}-label`}>{field.type === "content" ? "Heading (optional)" : "Label"}</label>
            <input id={`${id}-label`} type="text" value={field.label} onChange={event => update({ label: event.target.value })} />
            {field.type === "content" && <>
                <label htmlFor={`${id}-text`}>Text to show</label>
                <textarea id={`${id}-text`} rows={4} value={field.text ?? ""} onChange={event => update({ text: event.target.value })} />
            </>}
            {field.type === "select" && !field.optionsFrom && <>
                <label htmlFor={`${id}-options`}>Options, one per line</label>
                <textarea id={`${id}-options`} rows={4} defaultValue={(field.options ?? []).map(option => option.label).join("\n")}
                    onBlur={event => update({ options: readOptionLines(event.target.value, field.options) })} />
            </>}
            {field.type !== "content" && <>
                <label htmlFor={`${id}-help`}>Help text (optional)</label>
                <input id={`${id}-help`} type="text" value={field.help ?? ""}
                    onChange={event => update({ help: event.target.value || undefined })} />
                <label className="omny-check"><input type="checkbox" checked={field.required ?? false}
                    onChange={event => update({ required: event.target.checked })} />{" "}
                    {field.type === "checkbox" ? "Must be checked" : "Required"}</label>
                <ConditionEditor id={id} earlier={session.fields.slice(0, index)} condition={field.enabledWhen}
                    onChange={enabledWhen => update({ enabledWhen })} />
            </>}
        </div>}
        {message && <p className="omny-error">{message}</p>}
        <div className="omny-actions">
            {session.canMove(index, -1) && <button type="button" onClick={() => session.move(field.id, -1)}>Move up</button>}
            {session.canMove(index, 1) && <button type="button" onClick={() => session.move(field.id, 1)}>Move down</button>}
            {canRemove(field) && <button type="button" onClick={() => session.remove(field.id)}>Remove</button>}
        </div>
    </li>;
}

function ConditionEditor({ id, earlier, condition, onChange }: {
    id: string; earlier: readonly FormField[]; condition: Condition | undefined; onChange: (condition: Condition | undefined) => void;
}) {
    // Groups can be set by the application; the editor shows them without changing them.
    if (condition?.all || condition?.any) return <p className="omny-help">This field uses a combined condition.</p>;
    const inputs = earlier.filter(field => field.type !== "content");
    if (!inputs.length && !condition) return null;
    const source = inputs.find(field => field.id === condition?.field);
    const choice = source?.type === "checkbox" && condition?.op === "equals"
        ? (condition.value === true ? "answered" : "false") : condition?.op;
    return <>
        <label htmlFor={`${id}-when`}>Enable this field</label>
        <select id={`${id}-when`} value={condition?.field ?? ""} onChange={event =>
            onChange(event.target.value ? { field: event.target.value, op: "answered" } : undefined)}>
            <option value="">Always</option>
            {inputs.map(field => <option key={field.id} value={field.id}>When: {field.label || typeNames[field.type]}</option>)}
        </select>
        {source && <>
            <label htmlFor={`${id}-op`}>Condition</label>
            <select id={`${id}-op`} value={choice} onChange={event => {
                const op = event.target.value;
                onChange(op === "answered" ? { field: source.id, op }
                    : source.type === "checkbox" ? { field: source.id, op: "equals", value: false }
                        : { field: source.id, op, value: typeof condition?.value === "string" ? condition.value : "" });
            }}>
                {source.type === "checkbox"
                    ? <><option value="answered">is checked</option><option value="false">is not checked</option></>
                    : <><option value="answered">is answered</option><option value="equals">is</option><option value="notEquals">is not</option></>}
            </select>
            {source.type !== "checkbox" && condition?.op !== "answered" && <>
                <label htmlFor={`${id}-value`}>Value</label>
                {source.options
                    ? <select id={`${id}-value`} value={String(condition?.value ?? "")}
                        onChange={event => onChange({ ...condition, value: event.target.value })}>
                        <option value="">Choose…</option>
                        {source.options.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
                    </select>
                    : <input id={`${id}-value`} type="text" value={String(condition?.value ?? "")}
                        onChange={event => onChange({ ...condition, value: event.target.value })} />}
            </>}
        </>}
    </>;
}

/** Loads a session for these inputs and renders again whenever it changes. */
function useSession<T extends { load: () => Promise<void> }>(create: (changed: () => void) => T, client: FormClient, formId: string) {
    const [, render] = useReducer((count: number) => count + 1, 0);
    const [session, setSession] = useState<T>();
    useEffect(() => {
        let active = true;
        const next = create(() => { if (active) render(); });
        setSession(next);
        void next.load();
        return () => { active = false; };
    }, [client, formId]);
    return session;
}
