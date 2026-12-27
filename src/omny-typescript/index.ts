export type Tenant = { id: string };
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

export function defineApi(method: string, path: string, handle: ApiHandler, options: { public?: boolean } = {}) {
    return { method, path, handle, public: options.public === true };
}

export function createApi(domains: ReadonlyMap<string, Tenant>, api: ReturnType<typeof defineApi>[],
    auth?: TenantAuthorization) {
    const routes = new Map<string, ReturnType<typeof defineApi>>();
    for (const endpoint of api) {
        const key = `${endpoint.method} ${endpoint.path}`;
        if (routes.has(key)) throw new Error(`Duplicate endpoint: ${key}`);
        routes.set(key, endpoint);
    }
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
        return route.handle({ request, tenant, userId });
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
