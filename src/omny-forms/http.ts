import { FormFormatError, readAnswers, readFields, readInteger, readObject } from "./model.ts";
import type { FormChange, FormService } from "./service.ts";

export const formPermissions = { edit: "forms.edit", review: "forms.review" } as const;
export type FormPermission = typeof formPermissions[keyof typeof formPermissions];

export type FormsHandlerOptions = {
    service: FormService;
    /** Resolves the tenant that owns the request's forms. */
    tenant: (request: Request) => string | undefined | Promise<string | undefined>;
    /** Decides whether the caller can edit forms or read submissions. Reading and submitting a form is public. */
    authorize: (request: Request, tenantId: string, permission: FormPermission) => boolean | Promise<boolean>;
};

const noStore = { headers: { "cache-control": "no-store" } };
const json = (body: unknown, status = 200) => Response.json(body, { ...noStore, status });
const empty = (status: number) => new Response(null, { ...noStore, status });

/**
 * Serves the routes that FormEndpoints.cs serves. Returns undefined for paths outside /api/forms, so a host can
 * try its other routes. A host that uses cookie sessions must apply its CSRF check first.
 */
export function createFormsHandler({ service, tenant, authorize }: FormsHandlerOptions) {
    return async (request: Request): Promise<Response | undefined> => {
        const path = new URL(request.url).pathname;
        if (!path.startsWith("/api/forms/")) return undefined;
        let parts: string[];
        try {
            parts = path.slice("/api/forms/".length).split("/").map(decodeURIComponent);
        } catch {
            return empty(400);
        }
        const [formId = "", resource, item] = parts;
        const route = [request.method, resource ?? "", item === undefined ? "" : "item"].join(" ");
        if (!formId || parts.length > 3) return empty(404);
        const tenantId = await tenant(request);
        if (!tenantId) return empty(404);

        const allowed = (permission: FormPermission) => authorize(request, tenantId, permission);
        const body = async () => {
            try {
                return readObject(JSON.parse(await request.text()));
            } catch (error) {
                throw error instanceof SyntaxError ? new FormFormatError("Invalid JSON") : error;
            }
        };
        try {
            switch (route) {
                case "GET  ": {
                    const form = await service.find(tenantId, formId);
                    return form ? json(form) : empty(404);
                }
                case "GET versions ": {
                    if (!await allowed(formPermissions.review)) return empty(403);
                    const versions = await service.versions(tenantId, formId);
                    return versions.length ? json(versions) : empty(404);
                }
                case "GET versions item": {
                    if (!await allowed(formPermissions.review)) return empty(403);
                    const form = /^[1-9]\d{0,8}$/.test(item!) ? await service.find(tenantId, formId, Number(item)) : undefined;
                    return form ? json(form) : empty(404);
                }
                case "POST versions ": {
                    if (!await allowed(formPermissions.edit)) return empty(403);
                    const input = await body();
                    return changed(await service.edit(tenantId, formId, readInteger(input.baseVersion), readFields(input.fields)));
                }
                case "POST options item": {
                    const options = await service.options(tenantId, formId, item!, readAnswers((await body()).answers));
                    return options ? json(options) : empty(404);
                }
                case "POST submissions ": {
                    const input = await body();
                    const result = await service.submit(tenantId, formId, readInteger(input.version), readAnswers(input.answers));
                    return result.status === "accepted" ? json({ id: result.submission.id }, 201) : rejected(result);
                }
                case "GET submissions ": {
                    if (!await allowed(formPermissions.review)) return empty(403);
                    return json(await service.submissions(tenantId, formId));
                }
                default: return empty(404);
            }
        } catch (error) {
            if (error instanceof FormFormatError) return empty(400);
            throw error;
        }
    };
}

function changed(result: FormChange): Response {
    return result.status === "saved" ? json(result.form, 201) : rejected(result);
}

function rejected(result: { status: string; errors?: unknown }): Response {
    if (result.status === "invalid") return json(result.errors, 422);
    return empty(result.status === "versionChanged" ? 409 : 404);
}
