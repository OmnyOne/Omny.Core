export type SessionScope = Readonly<{ tenantId: string; domain: string }>;
export type SessionSubject = Readonly<{ issuer: string; subject: string }>;
export type BrowserSessionStore = {
    create(scope: SessionScope, hash: string, subject: SessionSubject): Promise<void>;
    find(scope: SessionScope, hash: string): Promise<SessionSubject | undefined>;
    rotate(scope: SessionScope, hash: string, nextHash: string): Promise<boolean>;
    remove(scope: SessionScope, hash: string): Promise<void>;
    revoke(scope: SessionScope, subject: SessionSubject): Promise<number>;
};

export const sessionCookieName = "__Host-omny_session";

export function sessionCookie(value: string | null): string {
    return `${sessionCookieName}=${value ?? ""}; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=${value ? 1800 : 0}`;
}

export function readSessionCookie(header: string | null): string | undefined {
    const cookies = (header ?? "").split(";").map(part => part.trim())
        .filter(part => part.startsWith(sessionCookieName + "="));
    if (cookies.length !== 1) return undefined;
    const token = cookies[0]!.slice(sessionCookieName.length + 1);
    return /^[A-Za-z0-9_-]{43}$/.test(token) ? token : undefined;
}

/** The configured origin must come from the trusted host or gateway. */
export function allowsSessionMutation(request: Request, origin: string): boolean {
    return request.headers.get("sec-fetch-site") === "same-origin" &&
        request.headers.get("origin") === origin && request.headers.get("x-omny-csrf") === "1";
}

export function sessionScope(tenantId: string, hostname: string): SessionScope {
    return { tenantId, domain: hostname.toLowerCase().replace(/\.+$/, "") };
}

export class BrowserSessions {
    private readonly store: BrowserSessionStore;

    constructor(store: BrowserSessionStore) { this.store = store; }

    async create(scope: SessionScope, subject: SessionSubject): Promise<string> {
        const token = newToken();
        await this.store.create(scope, await hash(token), subject);
        return token;
    }

    async find(scope: SessionScope, token: string): Promise<SessionSubject | undefined> {
        return this.store.find(scope, await hash(token));
    }

    async rotate(scope: SessionScope, token: string): Promise<string | undefined> {
        const next = newToken();
        if (await this.store.rotate(scope, await hash(token), await hash(next))) return next;
    }

    async remove(scope: SessionScope, token: string): Promise<void> {
        await this.store.remove(scope, await hash(token));
    }

    async revoke(scope: SessionScope, subject: SessionSubject): Promise<number> {
        return this.store.revoke(scope, subject);
    }
}

function newToken(): string {
    return btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32))))
        .replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

async function hash(value: string): Promise<string> {
    const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
    return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, "0")).join("");
}
