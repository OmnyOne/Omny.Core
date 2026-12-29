export type ApiOriginEndpoint = { domainName: string; originPath?: string };

export function parseApiOriginEndpoints(value: string): Record<string, ApiOriginEndpoint> {
    let parsed: unknown;
    try {
        parsed = JSON.parse(value);
    } catch {
        throw new Error("OMNY_API_ORIGINS_JSON must be a JSON object mapping origin names to HTTPS URLs.");
    }
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed))
        throw new Error("OMNY_API_ORIGINS_JSON must be a JSON object mapping origin names to HTTPS URLs.");

    const endpoints: Record<string, ApiOriginEndpoint> = {};
    for (const [name, value] of Object.entries(parsed)) {
        if (!/^[A-Za-z0-9_-]{1,64}$/.test(name) || typeof value !== "string")
            throw new Error("API origin names must be simple identifiers and endpoint values must be strings.");

        let endpoint: URL;
        try {
            endpoint = new URL(value);
        } catch {
            throw new Error(`API origin '${name}' must be an absolute HTTPS URL.`);
        }
        if (endpoint.protocol !== "https:" || endpoint.username || endpoint.password || endpoint.search || endpoint.hash
            || (endpoint.port && endpoint.port !== "443") || !isDnsName(endpoint.hostname))
            throw new Error(`API origin '${name}' must use an HTTPS DNS host without credentials, a nonstandard port, query, or fragment.`);

        const path = endpoint.pathname.replace(/\/+$/, "");
        endpoints[name] = { domainName: endpoint.hostname, ...(path ? { originPath: path } : {}) };
    }
    return endpoints;
}

export function apiOriginsForRoutes(routeOrigins: string[], managedOrigin: string,
    endpoints: Record<string, ApiOriginEndpoint>): string[] {
    if (!/^[A-Za-z0-9_-]{1,64}$/.test(managedOrigin))
        throw new Error("OMNY_MANAGED_API_ORIGIN must be a simple origin identifier.");
    if (Object.hasOwn(endpoints, managedOrigin))
        throw new Error(`API origin '${managedOrigin}' is reserved for the managed C# API.`);

    const origins = [...new Set(routeOrigins)];
    const invalid = origins.filter(origin => !/^[A-Za-z0-9_-]{1,64}$/.test(origin));
    if (invalid.length)
        throw new Error(`Route manifest contains invalid API origin names: ${invalid.join(", ")}.`);
    const missing = origins.filter(origin => origin !== managedOrigin && !Object.hasOwn(endpoints, origin));
    if (missing.length)
        throw new Error(`Configure HTTPS endpoints in OMNY_API_ORIGINS_JSON for API origins: ${missing.join(", ")}.`);
    const unused = Object.keys(endpoints).filter(origin => !origins.includes(origin));
    if (unused.length)
        throw new Error(`OMNY_API_ORIGINS_JSON contains origins not present in the route manifest: ${unused.join(", ")}.`);
    return origins;
}

export function apiOriginId(name: string): string {
    return `omny-api-${name}`;
}

export function cloudFrontApiRouteTarget(origin: string, pattern: string, availableOrigins: string[]):
    { pathPattern: string; targetOriginId: string } {
    if (!availableOrigins.includes(origin))
        throw new Error(`CloudFront route '${pattern}' targets API origin '${origin}', which has no configured origin.`);
    if (!pattern.startsWith("/") || pattern.startsWith("/**"))
        throw new Error(`CloudFront API route '${pattern}' must be an API path pattern, not a frontend fallback.`);
    return { pathPattern: pattern, targetOriginId: apiOriginId(origin) };
}

function isDnsName(host: string): boolean {
    return host.length <= 253 && host.split(".").every(label => label.length > 0 && label.length <= 63
        && /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/i.test(label));
}
