import * as pulumi from "@pulumi/pulumi";
import * as dynamic from "@pulumi/pulumi/dynamic/index.js";

export type CloudflareCnameInputs = { apiToken: string; zoneId: string; name: string; target: string };
export type CloudflareCnameOutputs = CloudflareCnameInputs & { created: boolean };

type Found = { id: string; type: string; name: string; content: string; proxied?: boolean };
type Fetcher = (input: string | URL | Request, init?: RequestInit) => Promise<Response>;

const plain = (host: string) => host.toLowerCase().replace(/\.$/, "");

function client(fetcher: Fetcher = globalThis.fetch) {
    const request = async (inputs: Pick<CloudflareCnameInputs, "apiToken" | "zoneId">, path: string, method = "GET", body?: unknown,
        allowMissing = false) => {
        const response = await fetcher(new URL(`https://api.cloudflare.com/client/v4/zones/${encodeURIComponent(inputs.zoneId)}/dns_records${path}`), {
            method,
            headers: { authorization: `Bearer ${inputs.apiToken}`, "content-type": "application/json" },
            ...(body === undefined ? {} : { body: JSON.stringify(body) }),
            signal: AbortSignal.timeout(15_000)
        });
        if (allowMissing && response.status === 404) return undefined;
        const result = await response.json().catch(() => undefined) as { success?: boolean; result?: unknown; errors?: { message?: string }[] } | undefined;
        if (!response.ok || !result?.success) {
            const reason = result?.errors?.map(error => error.message).filter(Boolean).join("; ");
            throw new Error(`Cloudflare DNS ${method} failed with HTTP ${response.status}${reason ? `: ${reason}` : ""}. The token needs the DNS Edit permission for the zone.`);
        }
        return result.result;
    };
    /** Finds the record to take over. Any other kind of record belongs to something else, so it stays. */
    const find = async (inputs: Pick<CloudflareCnameInputs, "apiToken" | "zoneId" | "name">) => {
        const records = ((await request(inputs, `?${new URLSearchParams({ name: inputs.name, per_page: "100" })}`)) as Found[])
            .filter(record => plain(record.name) === plain(inputs.name) && ["A", "AAAA", "CNAME"].includes(record.type));
        if (records.length === 0) return undefined;
        const [record] = records;
        if (records.length === 1 && record!.type === "CNAME" && /\.(cloudfront\.net|acm-validations\.aws)$/.test(plain(record!.content)))
            return record!;
        throw new Error(`${inputs.name} already has a DNS record for something else (${records.map(item => `${item.type} ${item.content}`).join(", ")}). `
            + "Remove it if this deployment should use the name.");
    };
    return { request, find };
}

/** Fails before a deployment changes anything when one of its names is in use, or the token cannot read the zone. */
export async function checkCloudflareNames(apiToken: string, zoneId: string, names: string[], fetcher?: Fetcher) {
    const { find } = client(fetcher);
    for (const name of names) await find({ apiToken, zoneId, name });
}

export function createCloudflareCnameProvider(fetcher?: Fetcher):
    dynamic.ResourceProvider<CloudflareCnameInputs, CloudflareCnameOutputs> {
    // Cloudflare's proxy would replace the certificate and hide the requested host, so it is always off.
    const body = (inputs: CloudflareCnameInputs) =>
        ({ type: "CNAME", name: inputs.name, content: plain(inputs.target), proxied: false, ttl: 1, comment: "Managed by the deployment" });
    return {
        async create(inputs) {
            const { request, find } = client(fetcher);
            const existing = await find(inputs);
            if (!existing) {
                const created = await request(inputs, "", "POST", body(inputs)) as Found;
                return { id: created.id, outs: { ...inputs, created: true } };
            }
            if (plain(existing.content) !== plain(inputs.target) || existing.proxied)
                await request(inputs, `/${existing.id}`, "PATCH", body(inputs));
            return { id: existing.id, outs: { ...inputs, created: false } };
        },
        async diff(_id, olds, news) {
            const replaces = (["zoneId", "name"] as const).filter(field => olds[field] !== news[field]);
            return { changes: replaces.length > 0 || olds.target !== news.target || olds.apiToken !== news.apiToken, replaces };
        },
        async update(id, olds, news) {
            if (plain(olds.target) !== plain(news.target)) await client(fetcher).request(news, `/${id}`, "PATCH", body(news));
            return { outs: { ...news, created: olds.created } };
        },
        async read(id, props) {
            if (!props) return { id: undefined };
            const record = await client(fetcher).request(props, `/${id}`, "GET", undefined, true) as Found | undefined;
            return record ? { id, props: { ...props, target: record.content } } : { id: undefined };
        },
        async delete(id, props) {
            // A record from before the first deployment is not this stack's to remove.
            if (props.created) await client(fetcher).request(props, `/${id}`, "DELETE", undefined, true);
        }
    };
}

export class CloudflareCname extends dynamic.Resource {
    constructor(name: string, args: pulumi.Inputs, opts?: pulumi.CustomResourceOptions) {
        super(createCloudflareCnameProvider(), name, { created: undefined, ...args },
            { ...opts, additionalSecretOutputs: ["apiToken"] }, "omny", "CloudflareCname");
    }
}
