import * as pulumi from "@pulumi/pulumi";
import * as dynamic from "@pulumi/pulumi/dynamic/index.js";

export const defaultNeonPgVersion = 19;

export type NeonDatabaseInputs = {
    apiKey: string;
    orgId: string;
    regionId: string;
    projectName: string;
    branchName: string;
    parentBranchId?: string;
    databaseName: string;
    roleName: string;
    /** Major version. Neon cannot upgrade a project in place, so changing it replaces the database. */
    pgVersion: number;
    pooled: boolean;
    minCu: number;
    maxCu: number;
    suspendTimeoutSeconds: number;
    deleteProjectOnDestroy: boolean;
};

export type NeonDatabaseOutputs = NeonDatabaseInputs & {
    projectId: string;
    defaultBranchId: string;
    branchId: string;
    connectionString: string;
    createdProject: boolean;
    createdBranch: boolean;
};

type Json = Record<string, unknown>;
type Fetcher = (input: string | URL | Request, init?: RequestInit) => Promise<Response>;

export function createNeonProvider(fetcher?: Fetcher):
    dynamic.ResourceProvider<NeonDatabaseInputs, NeonDatabaseOutputs> {
    const request = async (apiKey: string, path: string, method = "GET", body?: unknown, allowMissing = false) => {
        const url = new URL(`/api/v2${path}`, "https://console.neon.tech");
        const init: RequestInit = {
            method,
            headers: {
                accept: "application/json",
                authorization: `Bearer ${apiKey}`,
                ...(body === undefined ? {} : { "content-type": "application/json" })
            },
            ...(body === undefined ? {} : { body: JSON.stringify(body) }),
            signal: AbortSignal.timeout(15_000)
        };
        const response = fetcher ? await fetcher(url, init) : await globalThis.fetch(url, init);
        if (allowMissing && response.status === 404) return undefined;
        if (!response.ok)
            throw new Error(`Neon API ${method} ${path} failed with HTTP ${response.status}.`);
        if (response.status === 204) return {};
        return await response.json() as Json;
    };

    const operationIds = (result: Json) => Array.isArray(result.operations)
        ? result.operations.map(operation => typeof operation === "object" && operation !== null
            && typeof (operation as Json).id === "string" ? (operation as Json).id as string : undefined)
            .filter((id): id is string => id !== undefined)
        : [];

    const waitForOperations = async (apiKey: string, projectId: string, operations: string[]) => {
        for (const operationId of operations) {
            const deadline = Date.now() + 120_000;
            let delay = 250;
            while (true) {
                const result = await request(apiKey,
                    `/projects/${encodeURIComponent(projectId)}/operations/${encodeURIComponent(operationId)}`) as Json;
                const operation = result.operation as Json | undefined;
                const status = operation?.status;
                if (status === "finished" || status === "skipped") break;
                if (status === "failed" || status === "error" || status === "cancelled")
                    throw new Error(`Neon operation ${operationId} ended with status ${String(status)}.`);
                if (Date.now() >= deadline)
                    throw new Error(`Neon operation ${operationId} did not finish within 120 seconds.`);
                await new Promise(resolve => setTimeout(resolve, delay));
                delay = Math.min(delay * 2, 4_000);
            }
        }
    };

    const projectIdOf = (value: unknown): string => {
        if (typeof value !== "object" || value === null || typeof (value as Json).id !== "string")
            throw new Error("Neon API response did not include a project ID.");
        return (value as Json).id as string;
    };

    const branchIdOf = (value: unknown): string => {
        if (typeof value !== "object" || value === null || typeof (value as Json).id !== "string")
            throw new Error("Neon API response did not include a branch ID.");
        return (value as Json).id as string;
    };

    const listProjects = async (inputs: NeonDatabaseInputs) => {
        const query = new URLSearchParams({ org_id: inputs.orgId, search: inputs.projectName, limit: "100" });
        const result = await request(inputs.apiKey, `/projects?${query}`) as Json;
        return Array.isArray(result.projects) ? result.projects as Json[] : [];
    };

    const listBranches = async (apiKey: string, projectId: string, name?: string) => {
        const query = new URLSearchParams({ limit: "100", ...(name ? { search: name } : {}) });
        const result = await request(apiKey, `/projects/${encodeURIComponent(projectId)}/branches?${query}`) as Json;
        return Array.isArray(result.branches) ? result.branches as Json[] : [];
    };

    const connectionUri = async (inputs: NeonDatabaseInputs, projectId: string, branchId: string) => {
        const query = new URLSearchParams({
            branch_id: branchId,
            database_name: inputs.databaseName,
            role_name: inputs.roleName,
            pooled: String(inputs.pooled)
        });
        const result = await request(inputs.apiKey,
            `/projects/${encodeURIComponent(projectId)}/connection_uri?${query}`) as Json;
        if (typeof result.uri !== "string" || !/^postgres(?:ql)?:\/\//.test(result.uri))
            throw new Error("Neon API did not return a PostgreSQL connection URI.");
        return result.uri;
    };

    return {
        async check(_olds, news) {
            const failures: dynamic.CheckFailure[] = [];
            for (const field of ["apiKey", "orgId", "regionId", "projectName", "branchName", "databaseName", "roleName"] as const)
                if (typeof news[field] !== "string" || !news[field].trim())
                    failures.push({ property: field, reason: "A non-empty value is required." });
            if (!Number.isInteger(news.pgVersion)) failures.push({ property: "pgVersion", reason: "A major version is required." });
            if (!(news.minCu > 0)) failures.push({ property: "minCu", reason: "minCu must be greater than zero." });
            if (news.maxCu < news.minCu) failures.push({ property: "maxCu", reason: "maxCu must be at least minCu." });
            if (news.suspendTimeoutSeconds < 0 && news.suspendTimeoutSeconds !== -1)
                failures.push({ property: "suspendTimeoutSeconds", reason: "Use -1 or a non-negative number of seconds." });
            return { inputs: news, failures };
        },

        async create(inputs) {
            let createdProjectId: string | undefined;
            try {
                const matches = (await listProjects(inputs)).filter(project => project.name === inputs.projectName);
                if (matches.length > 1)
                    throw new Error(`More than one Neon project is named '${inputs.projectName}' in organization '${inputs.orgId}'.`);

                let project: Json | undefined = matches[0];
                let createdProject = false;
                if (project && project.pg_version !== undefined && project.pg_version !== inputs.pgVersion)
                    throw new Error(`Neon project '${inputs.projectName}' runs PostgreSQL ${String(project.pg_version)}, not ${inputs.pgVersion}.`);
                if (!project) {
                    const result = await request(inputs.apiKey, "/projects", "POST", {
                        project: {
                            name: inputs.projectName,
                            org_id: inputs.orgId,
                            region_id: inputs.regionId,
                            pg_version: inputs.pgVersion,
                            default_endpoint_settings: {
                                autoscaling_limit_min_cu: inputs.minCu,
                                autoscaling_limit_max_cu: inputs.maxCu,
                                suspend_timeout_seconds: inputs.suspendTimeoutSeconds
                            }
                        }
                    }) as Json;
                    project = result.project as Json | undefined;
                    const projectId = projectIdOf(project);
                    createdProjectId = projectId;
                    createdProject = true;
                    await waitForOperations(inputs.apiKey, projectId, operationIds(result));
                }

                if (!project) throw new Error("Neon API did not return the created project.");
                const projectId = projectIdOf(project);
                const branches = await listBranches(inputs.apiKey, projectId, inputs.branchName);
                const branchMatches = branches.filter(branch => branch.name === inputs.branchName);
                if (branchMatches.length > 1)
                    throw new Error(`More than one Neon branch is named '${inputs.branchName}' in project '${projectId}'.`);

                const defaultBranchId = typeof project.default_branch_id === "string"
                    ? project.default_branch_id
                    : branchIdOf((await listBranches(inputs.apiKey, projectId)).find(branch => branch.default === true));
                const parentBranchId = inputs.parentBranchId ?? defaultBranchId;
                let branch: Json | undefined = branchMatches[0];
                let createdBranch = false;
                if (branch && branch.parent_id !== parentBranchId)
                    throw new Error(`Neon branch '${inputs.branchName}' already exists with a different parent.`);
                if (!branch) {
                    const result = await request(inputs.apiKey, `/projects/${encodeURIComponent(projectId)}/branches`, "POST", {
                        branch: { name: inputs.branchName, parent_id: parentBranchId },
                        endpoints: [{
                            type: "read_write",
                            autoscaling_limit_min_cu: inputs.minCu,
                            autoscaling_limit_max_cu: inputs.maxCu,
                            suspend_timeout_seconds: inputs.suspendTimeoutSeconds
                        }]
                    }) as Json;
                    branch = result.branch as Json | undefined;
                    const branchId = branchIdOf(branch);
                    createdBranch = true;
                    await waitForOperations(inputs.apiKey, projectId, operationIds(result));
                }

                const branchId = branchIdOf(branch);
                return {
                    id: `${projectId}/${branchId}`,
                    outs: {
                        ...inputs,
                        projectId,
                        defaultBranchId,
                        parentBranchId,
                        branchId,
                        connectionString: await connectionUri(inputs, projectId, branchId),
                        createdProject,
                        createdBranch
                    }
                };
            } catch (error) {
                if (createdProjectId) {
                    try {
                        await request(inputs.apiKey, `/projects/${encodeURIComponent(createdProjectId)}`, "DELETE", undefined, true);
                    } catch (cleanupError) {
                        throw new Error(`Neon provisioning failed and project cleanup also failed: ${String(cleanupError)}.`);
                    }
                }
                throw error;
            }
        },

        async diff(_id, olds, news) {
            const replace = ["orgId", "regionId", "projectName", "branchName", "parentBranchId", "databaseName", "roleName",
                "pgVersion", "pooled", "minCu", "maxCu", "suspendTimeoutSeconds", "deleteProjectOnDestroy"] as const;
            // Provisioning fills in the parent branch, so an unset input is not a change.
            const replaces = replace.filter(field => news[field] !== undefined && olds[field] !== news[field]);
            return {
                changes: replaces.length > 0 || olds.apiKey !== news.apiKey,
                ...(replaces.length ? { replaces: [...replaces], deleteBeforeReplace: true } : {})
            };
        },

        async update(_id, olds, news) {
            return { outs: { ...olds, apiKey: news.apiKey } };
        },

        async read(id, props) {
            if (!props) return { id: undefined };
            const result = await request(props.apiKey, `/projects/${encodeURIComponent(props.projectId)}`, "GET", undefined, true) as Json | undefined;
            if (!result?.project) return { id: undefined };
            const branchResult = await request(props.apiKey,
                `/projects/${encodeURIComponent(props.projectId)}/branches/${encodeURIComponent(props.branchId)}`, "GET", undefined, true) as Json | undefined;
            if (!branchResult?.branch) return { id: undefined };
            return {
                id,
                props: { ...props, connectionString: await connectionUri(props, props.projectId, props.branchId) }
            };
        },

        async delete(id, props) {
            const [projectId, branchId] = id.split("/");
            if (props.createdBranch)
                await request(props.apiKey, `/projects/${encodeURIComponent(projectId!)}/branches/${encodeURIComponent(branchId!)}`, "DELETE", undefined, true);
            if (props.createdProject && props.deleteProjectOnDestroy)
                await request(props.apiKey, `/projects/${encodeURIComponent(projectId!)}`, "DELETE", undefined, true);
        }
    };
}

/** Npgsql reads key/value settings, not the URI that the Neon API returns. */
export function npgsqlConnectionString(uri: string) {
    const url = new URL(uri);
    const settings = {
        Host: url.hostname,
        ...(url.port ? { Port: url.port } : {}),
        Database: decodeURIComponent(url.pathname.slice(1)),
        Username: decodeURIComponent(url.username),
        Password: decodeURIComponent(url.password),
        "SSL Mode": "VerifyFull"
    };
    return Object.entries(settings).map(([key, value]) =>
        `${key}=${/^[\w.-]+$/.test(value) ? value : `"${value.replaceAll('"', '""')}"`}`).join(";");
}

export class NeonDatabase extends dynamic.Resource {
    declare readonly projectId: pulumi.Output<string>;
    declare readonly defaultBranchId: pulumi.Output<string>;
    declare readonly branchId: pulumi.Output<string>;
    declare readonly connectionString: pulumi.Output<string>;

    constructor(name: string, args: pulumi.Inputs, opts?: pulumi.CustomResourceOptions) {
        // Pulumi exposes only the outputs of a dynamic resource that its inputs name.
        super(createNeonProvider(), name, {
            projectId: undefined, defaultBranchId: undefined, branchId: undefined, connectionString: undefined, ...args
        }, {
            ...opts,
            additionalSecretOutputs: [...(opts?.additionalSecretOutputs ?? []), "apiKey", "connectionString"]
        }, "omny", "NeonDatabase");
    }
}
