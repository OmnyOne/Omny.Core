import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";

type Behavior = {
    targetOriginId: string; viewerProtocolPolicy: string; allowedMethods: string[]; cachedMethods: string[]; compress: boolean;
    cachePolicyId: string; originRequestPolicyId?: string;
    functionAssociations: { eventType: string; functionArn: pulumi.Input<string> }[];
};
type Origin = {
    originId: string; domainName: pulumi.Input<string>; originPath: pulumi.Input<string | undefined>;
    connectionAttempts: number; connectionTimeout: number; originAccessControlId?: pulumi.Input<string>;
    customOriginConfig?: {
        httpPort: number; httpsPort: number; originProtocolPolicy: string; originSslProtocols: string[];
        originReadTimeout: number; originKeepaliveTimeout: number;
    };
    customHeaders: { name: string; value: pulumi.Input<string> }[];
};

/**
 * A CloudFront SaaS Manager distribution that serves the same origins in the same way as the deployment's own, for
 * domains that customers bring. The application adds each one as a distribution tenant while it runs.
 */
export function addCustomDomainDistribution(name: string, edge: {
    comment: string; origins: Origin[]; defaultCacheBehavior: Behavior;
    orderedCacheBehaviors: (Behavior & { pathPattern: string })[];
}, tags: Record<string, string>, provider: aws.Provider) {
    const behavior = ({ allowedMethods, cachedMethods, ...rest }: Behavior) =>
        ({ ...rest, allowedMethods: { items: allowedMethods, cachedMethods } });
    const connections = new aws.cloudfront.ConnectionGroup(`${name}-connections`, {
        name: `${name}-connections`, enabled: true, tags
    }, { provider });
    const distribution = new aws.cloudfront.MultitenantDistribution(name, {
        comment: edge.comment,
        enabled: true,
        httpVersion: "http2and3",
        defaultRootObject: "index.html",
        origins: edge.origins.map(({ originId, customOriginConfig, customHeaders, originPath, ...origin }) => ({
            id: originId,
            domainName: origin.domainName,
            originPath,
            connectionAttempts: origin.connectionAttempts,
            connectionTimeout: origin.connectionTimeout,
            originAccessControlId: origin.originAccessControlId,
            ...(customOriginConfig ? { customOriginConfigs: [customOriginConfig] } : {}),
            customHeaders: customHeaders.map(header => ({ headerName: header.name, headerValue: header.value }))
        })),
        defaultCacheBehavior: behavior(edge.defaultCacheBehavior),
        cacheBehaviors: edge.orderedCacheBehaviors.map(route => ({ ...behavior(route), pathPattern: route.pathPattern })),
        restrictions: { geoRestriction: { restrictionType: "none" } },
        // Each tenant brings its own certificate.
        viewerCertificate: { cloudfrontDefaultCertificate: true },
        tenantConfig: {},
        tags
    }, { provider });
    return { distribution, connections };
}

/**
 * Tells the application where its distribution is, and lets it manage tenants there. The distribution depends on the
 * functions' URLs, so a function cannot be given this in its environment.
 */
export function publishCustomDomains(name: string, parameterName: string,
    custom: ReturnType<typeof addCustomDomainDistribution>, roles: aws.iam.Role[], tags: Record<string, string>,
    region: string, provider: aws.Provider) {
    const parameter = new aws.ssm.Parameter(`${name}-parameter`, {
        name: parameterName,
        type: "String",
        value: pulumi.jsonStringify({
            distributionId: custom.distribution.id,
            connectionGroupId: custom.connections.id,
            routingEndpoint: custom.connections.routingEndpoint
        }),
        tags
    }, { provider });
    const account = aws.getCallerIdentityOutput({}, { provider }).accountId;
    const policy = pulumi.jsonStringify({ Version: "2012-10-17", Statement: [
        { Effect: "Allow", Action: "ssm:GetParameter",
            Resource: pulumi.interpolate`arn:aws:ssm:${region}:${account}:parameter${parameterName}` },
        { Effect: "Allow", Action: [
            "cloudfront:CreateDistributionTenant", "cloudfront:GetDistributionTenant",
            "cloudfront:GetDistributionTenantByDomain", "cloudfront:UpdateDistributionTenant",
            "cloudfront:DeleteDistributionTenant", "cloudfront:GetManagedCertificateDetails", "cloudfront:TagResource"
        ], Resource: [custom.distribution.arn, custom.connections.arn,
            pulumi.interpolate`arn:aws:cloudfront::${account}:distribution-tenant/*`] },
        // CloudFront requests and reads each tenant's certificate as the caller. These have no narrower resource.
        { Effect: "Allow", Action: ["acm:RequestCertificate", "acm:AddTagsToCertificate"], Resource: "*" },
        { Effect: "Allow", Action: ["acm:DescribeCertificate", "acm:DeleteCertificate"],
            Resource: pulumi.interpolate`arn:aws:acm:us-east-1:${account}:certificate/*` }
    ] });
    roles.forEach((role, index) => new aws.iam.RolePolicy(`${name}-access-${index}`,
        { role: role.id, policy }, { provider }));
    return parameter;
}
