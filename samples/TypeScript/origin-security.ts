import { timingSafeEqual } from "node:crypto";

export function resolveTenantHost(originSecret: string | undefined, headers: Headers,
    fallbackHost: string): string | undefined {
    if (!originSecret) return fallbackHost || undefined;

    const expected = Buffer.from(originSecret);
    const credential = Buffer.from(headers.get("x-omny-origin-secret") ?? "");
    const domain = headers.get("x-omny-tenant-domain") ?? "";
    if (!credential.length || credential.length !== expected.length || !timingSafeEqual(credential, expected)
        || !isDnsName(domain)) return undefined;
    return domain;
}

function isDnsName(host: string): boolean {
    return host.length <= 253 && host.split(".").every(label => label.length > 0 && label.length <= 63
        && /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/i.test(label));
}
