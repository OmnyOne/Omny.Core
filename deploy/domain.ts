import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { CloudflareCname } from "./cloudflare-dns.ts";

export type DnsRecord = { name: string; type: "CNAME"; value: string };
export type DnsZone = { apiToken: string; zoneId: string };

/**
 * A certificate for a domain and its direct subdomains, which AWS renews while its validation record exists. ACM gives
 * every certificate for the same domain and account the same record, so a replacement needs no new DNS change.
 */
export function addPublicDomain(domain: string, name: string, tags: Record<string, string>, region: string,
    provider: aws.Provider, zone?: DnsZone) {
    if (!/^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$/.test(domain) || domain.length > 253)
        throw new Error("The public domain must be a lowercase domain name without a scheme, port, or path.");
    const names = [domain, `*.${domain}`];
    // CloudFront reads certificates only from this region.
    const certificateProvider = region === "us-east-1" ? provider : new aws.Provider(`${name}-provider`, { region: "us-east-1" });
    const certificate = new aws.acm.Certificate(name, {
        domainName: domain, subjectAlternativeNames: [names[1]!], validationMethod: "DNS", tags
    }, { provider: certificateProvider });
    const withoutDot = (host: string) => host.replace(/\.$/, "");
    const validation = certificate.domainValidationOptions.apply(options => ({
        name: withoutDot(options[0]!.resourceRecordName), value: withoutDot(options[0]!.resourceRecordValue)
    }));
    const addRecord = (suffix: string, record: pulumi.Input<string>, target: pulumi.Input<string>) => zone
        ? [new CloudflareCname(`${name}-${suffix}`, { apiToken: pulumi.secret(zone.apiToken), zoneId: zone.zoneId, name: record, target })]
        : [];
    const proof = addRecord("validation", validation.name, validation.value);
    // CloudFront refuses a certificate that is still pending, so wait, but not for the default 75 minutes.
    const issued = new aws.acm.CertificateValidation(name, { certificateArn: certificate.arn },
        { provider: certificateProvider, dependsOn: proof, customTimeouts: { create: "15m" } });
    return {
        aliases: names,
        certificateArn: issued.certificateArn,
        /** The domain, once its certificate is issued. */
        domain: issued.certificateArn.apply(() => domain),
        /** Points the domain at the distribution when the zone is managed, and lists every record either way. */
        connect(target: pulumi.Input<string>): pulumi.Output<DnsRecord[]> {
            addRecord("record", names[0]!, target);
            addRecord("wildcard-record", names[1]!, target);
            return pulumi.all([validation, target]).apply(([proofRecord, value]) => [
                ...names.map(record => ({ name: record, type: "CNAME" as const, value })),
                { ...proofRecord, type: "CNAME" as const }
            ]);
        }
    };
}
