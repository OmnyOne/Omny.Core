import * as aws from "@pulumi/aws";

/**
 * Exposes a function to CloudFront without API Gateway. The URL is public, so the application must reject requests
 * that lack the origin secret, exactly as it does behind API Gateway. The provider adds the two public permissions,
 * which allow invocation only through the URL.
 */
export function addFunctionUrl(name: string, fn: aws.lambda.Function, target: "aws" | "floci", provider?: aws.Provider) {
    const endpoint = new aws.lambda.FunctionUrl(`${name}-url`, {
        functionName: fn.name, authorizationType: "NONE", invokeMode: "BUFFERED"
    }, { provider });
    return {
        url: endpoint.functionUrl,
        // The emulator's CloudFront cannot resolve function URL hosts, but the emulator also serves them by path.
        domainName: target === "floci" ? "localhost" : endpoint.functionUrl.apply(value => new URL(value).hostname),
        originPath: target === "floci" ? endpoint.urlId.apply(id => `/lambda-url/${id}`) : undefined
    };
}
