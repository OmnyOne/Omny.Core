import { readDefinition } from "./model.ts";
import type { Answers, FormDefinition, FormError, FormField, FormOption, FormSubmission } from "./model.ts";

export type SaveResult =
    | { status: "saved"; form: FormDefinition }
    | { status: "invalid"; errors: FormError[] }
    | { status: "versionChanged" };
export type SendResult =
    | { status: "accepted"; id: string }
    | { status: "invalid"; errors: FormError[] }
    | { status: "versionChanged" };

/** Calls the form routes of either backend. */
export class FormClient {
    private readonly request: typeof fetch;

    constructor(request: typeof fetch = (input, init) => fetch(input, init)) {
        this.request = request;
    }

    async find(formId: string, version?: number): Promise<FormDefinition | undefined> {
        const response = await this.send(formId, version === undefined ? "" : `/versions/${version}`);
        if (response.status === 404) return undefined;
        return readDefinition(await success(response).json());
    }

    async options(formId: string, fieldId: string, answers: Answers): Promise<FormOption[]> {
        return success(await this.send(formId, `/options/${encodeURIComponent(fieldId)}`, { answers })).json();
    }

    async save(formId: string, baseVersion: number, fields: FormField[]): Promise<SaveResult> {
        const response = await this.send(formId, "/versions", { baseVersion, fields });
        if (response.status === 409) return { status: "versionChanged" };
        if (response.status === 422) return { status: "invalid", errors: await response.json() };
        return { status: "saved", form: readDefinition(await success(response).json()) };
    }

    async submit(formId: string, version: number, answers: Answers): Promise<SendResult> {
        const response = await this.send(formId, "/submissions", { version, answers });
        if (response.status === 409) return { status: "versionChanged" };
        if (response.status === 422) return { status: "invalid", errors: await response.json() };
        return { status: "accepted", id: (await success(response).json()).id };
    }

    async submissions(formId: string): Promise<FormSubmission[]> {
        return success(await this.send(formId, "/submissions")).json();
    }

    private send(formId: string, path: string, body?: unknown): Promise<Response> {
        return this.request(`/api/forms/${encodeURIComponent(formId)}${path}`, body === undefined ? undefined : {
            method: "POST",
            headers: { "content-type": "application/json", "X-Omny-CSRF": "1" },
            body: JSON.stringify(body)
        });
    }
}

function success(response: Response): Response {
    if (!response.ok) throw new Error(`The form request failed with status ${response.status}`);
    return response;
}
