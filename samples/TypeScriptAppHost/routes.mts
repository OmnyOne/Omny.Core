export type Route = { Origin: string; Pattern: string; Frontend: boolean };
export type DeploymentManifest = { Routes: Route[]; TraceSamplingRate: number };

export const routeDeclarations: Route[] = [
    { Origin: "api", Pattern: "/api", Frontend: false },
    { Origin: "api", Pattern: "/api/*", Frontend: false },
    { Origin: "api", Pattern: "/auth", Frontend: false },
    { Origin: "api", Pattern: "/auth/*", Frontend: false },
    { Origin: "typescript", Pattern: "/api/sample", Frontend: false },
    { Origin: "typescript", Pattern: "/api/sample/*", Frontend: false },
    { Origin: "typescript", Pattern: "/typescript/*", Frontend: false },
    { Origin: "ui", Pattern: "/**", Frontend: true }
];

export function orderedRoutes(routes: Route[]): Route[] {
    if (routes.filter(route => route.Pattern === "/**" && route.Frontend).length !== 1
        || routes.filter(route => route.Pattern === "/**").length !== 1)
        throw new Error("One frontend must own the /** fallback route.");
    if (new Set(routes.map(route => route.Pattern.toLowerCase())).size !== routes.length)
        throw new Error("Gateway patterns must be unique.");
    if (routes.some(route => !/^\/(?:[A-Za-z0-9_-]+(?:\/[A-Za-z0-9_.-]+)*|\*\*)$/.test(route.Pattern)
        && !/^\/(?:[A-Za-z0-9_-]+(?:\/[A-Za-z0-9_.-]+)*)\/\*$/.test(route.Pattern)))
        throw new Error("Use literal routes, prefix routes ending in /*, or /**.");
    return [...routes].sort((left, right) => Number(left.Pattern === "/**") - Number(right.Pattern === "/**")
        || right.Pattern.replace(/\*+$/, "").length - left.Pattern.replace(/\*+$/, "").length
        || (left.Pattern < right.Pattern ? -1 : left.Pattern > right.Pattern ? 1 : 0));
}

export function toYarpPattern(pattern: string): string {
    return pattern === "/**" ? "/{**remaining}"
        : pattern.endsWith("/*") ? `${pattern.slice(0, -1)}{**remaining}` : pattern;
}

export function deploymentManifest(routes: Route[], traceSamplingRate: number): DeploymentManifest {
    if (!Number.isFinite(traceSamplingRate) || traceSamplingRate < 0 || traceSamplingRate > 1)
        throw new Error("The trace sampling rate must be between 0 and 1.");
    return { Routes: orderedRoutes(routes), TraceSamplingRate: traceSamplingRate };
}
