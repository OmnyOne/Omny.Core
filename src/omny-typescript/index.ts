export type Tenant = { id: string; type?: string; subtype?: string };

function scopePart(value: string): string {
    if (!value.trim()) throw new Error("Tenant scope identifiers must have a value");
    return value.replaceAll("%", "%25").replaceAll("/", "%2F");
}

export const tenantScope = {
    default: "default",
    type: (type: string) => `type/${scopePart(type)}`,
    subtype: (type: string, subtype: string) => `subtype/${scopePart(type)}/${scopePart(subtype)}`,
    tenant: (id: string) => `tenant/${scopePart(id)}`
} as const;

export function* tenantScopes(tenant: Tenant): Iterable<string> {
    yield tenantScope.tenant(tenant.id);
    if (tenant.type) {
        if (tenant.subtype) yield tenantScope.subtype(tenant.type, tenant.subtype);
        yield tenantScope.type(tenant.type);
    }
    yield tenantScope.default;
}

export type TenantRule<T> = Readonly<{ scope: string; value: T }>;
export type TenantRuleStore<T> = (tenant: Tenant, signal?: AbortSignal) =>
    readonly TenantRule<T>[] | Promise<readonly TenantRule<T>[]>;

function indexRules<T>(rules: readonly TenantRule<T>[]): Map<string, TenantRule<T>> {
    const indexed = new Map<string, TenantRule<T>>();
    for (const rule of rules) {
        if (indexed.has(rule.scope)) throw new Error(`Duplicate tenant scope: ${rule.scope}`);
        indexed.set(rule.scope, rule);
    }
    return indexed;
}

export class TenantResolver<T> {
    private readonly registered: ReadonlyMap<string, TenantRule<T>>;

    private readonly store: TenantRuleStore<T> | undefined;

    constructor(rules: readonly TenantRule<T>[], store?: TenantRuleStore<T>) {
        this.store = store;
        this.registered = indexRules(rules);
    }

    async resolve(tenant: Tenant, signal?: AbortSignal): Promise<TenantRule<T> | undefined> {
        const configured = this.store ? indexRules(await this.store(tenant, signal)) : undefined;
        for (const scope of tenantScopes(tenant)) {
            const rule = configured?.get(scope) ?? this.registered.get(scope);
            if (rule) return rule;
        }
    }
}
export type Oidc = { issuer: string; audience: string };
type Lookup<T> = (tenant: Tenant) => T | undefined | Promise<T | undefined>;
export type Environment = Readonly<Record<string, string | undefined>>;

export function tenantFor(url: URL, domains: ReadonlyMap<string, Tenant>): Tenant | undefined {
    return domains.get(url.hostname.toLowerCase().replace(/\.$/, ""));
}

export async function tenantDatabase(tenant: Tenant, env: Environment, lookup?: Lookup<string>): Promise<string> {
    const connection = await lookup?.(tenant) ?? env.OMNY_DATABASE_URL;
    if (!connection) throw new Error("OMNY_DATABASE_URL is required");
    return connection;
}

export type ApiContext = { request: Request; tenant: Tenant; userId?: string };
export type ApiHandler = (context: ApiContext) => Response | Promise<Response>;
export type TenantAuthorization = {
    oidc: Lookup<Oidc>;
    verifyBearer: (token: string, oidc: Oidc) => Promise<boolean | string>;
};

export function defineApi(method: string, path: string, handle: ApiHandler,
    options: { public?: boolean; scope?: string } = {}) {
    return { method, path, handle, public: options.public === true, scope: options.scope ?? tenantScope.default };
}

export function createApi(domains: ReadonlyMap<string, Tenant>,
    api: ReadonlyArray<{ method: string; path: string; handle: ApiHandler; public: boolean; scope?: string }>,
    auth?: TenantAuthorization) {
    const groups = new Map<string, { public: boolean; rules: TenantRule<ApiHandler>[] }>();
    for (const endpoint of api) {
        const key = `${endpoint.method} ${endpoint.path}`;
        const group = groups.get(key) ?? { public: endpoint.public, rules: [] };
        if (group.public !== endpoint.public) throw new Error(`Conflicting authorization for endpoint: ${key}`);
        group.rules.push({ scope: endpoint.scope ?? tenantScope.default, value: endpoint.handle });
        groups.set(key, group);
    }
    const routes = new Map(Array.from(groups, ([key, group]) =>
        [key, { public: group.public, handler: new TenantResolver(group.rules) }]));
    return async (request: Request): Promise<Response> => {
        const url = new URL(request.url);
        const route = routes.get(`${request.method} ${url.pathname}`);
        if (!route) return new Response("Not found", { status: 404 });
        const tenant = tenantFor(url, domains);
        if (!tenant) return new Response("Unknown tenant", { status: 404 });
        let userId: string | undefined;
        if (!route.public) {
            const bearer = /^Bearer (\S+)$/i.exec(request.headers.get("authorization") ?? "")?.[1];
            const oidc = bearer ? await auth?.oidc(tenant) : undefined;
            const verified = auth && bearer && oidc ? await auth.verifyBearer(bearer, oidc) : false;
            if (!verified) {
                return new Response(null, { status: 401, headers: { "www-authenticate": "Bearer" } });
            }
            userId = typeof verified === "string" ? verified : undefined;
        }
        const handler = await route.handler.resolve(tenant, request.signal);
        return handler ? handler.value({ request, tenant, userId }) : new Response("Not found", { status: 404 });
    };
}

export function event<T>(name: string) {
    const listeners: Array<(message: T) => void | Promise<void>> = [];
    return {
        name,
        handle(listener: (message: T) => void | Promise<void>) { listeners.push(listener); },
        async publish(message: T) {
            for (const listener of listeners) await listener(message);
        }
    };
}
