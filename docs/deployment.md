# Deployment

The Pulumi program reads the AppHost route manifest. The default target creates a Cloudflare Pages project, an AWS API Gateway HTTP API backed by Lambda, and a CloudFront distribution that fronts both. Pulumi provisions cloud resources. Wrangler uploads the frontend and, for the Cloudflare target, the Worker. Run the database migration as a release step before directing traffic to the new API.

## Export the AppHost routes

From the repository root:

```sh
mkdir -p deploy/.work
export OMNY_ROUTE_MANIFEST="$PWD/deploy/.work/routes.json"
OMNY_EXPORT_ROUTES_ONLY=1 dotnet run --project samples/AppHost
```

The manifest contains ordered paths, origin names, and the frontend flag. Keep the optional local TypeScript resource disabled when exporting the sample's single-API topology.

## Default AWS and Pages target

Set `OMNY_PULUMI_STATE_BUCKET` to an existing private S3 bucket. The wrapper uses its `s3://` backend by default. Set `OMNY_PULUMI_BACKEND` to override it and `OMNY_PULUMI_STACK` to select a stack. Use AWS and Cloudflare provider credentials, `AWS_REGION`, `CLOUDFLARE_ACCOUNT_ID`, `OMNY_PAGES_PROJECT`, `OMNY_PUBLIC_DOMAIN`, and `OMNY_ACM_CERTIFICATE_ARN` (an ACM certificate for the public domain in us-east-1). The PostgreSQL connection needs to be reachable from Lambda. For a private database, set comma-separated `OMNY_VPC_SUBNET_IDS` and `OMNY_VPC_SECURITY_GROUP_IDS` for an existing VPC with database access and any outbound access OIDC needs.

Publish the API host for a Linux ARM64 environment compatible with Amazon Linux 2023. The ZIP must contain the executable `Omny.Sample.ApiHost`, its publish output, and the executable [run.sh](../deploy/run.sh) at its root. Use the Lambda Web Adapter ARM64 layer ARN for the selected region in `OMNY_LAMBDA_ADAPTER_LAYER_ARN` and pass the archive path in `OMNY_LAMBDA_ZIP`. [Lambda Web Adapter ZIP configuration](https://github.com/aws/aws-lambda-web-adapter#zip-packages)

```sh
# Run the publish on a compatible Linux ARM64 build agent with the AOT toolchain.
dotnet publish samples/ApiHost -c Release -r linux-arm64 -p:PublishAot=true -o deploy/.work/lambda
cp deploy/run.sh deploy/.work/lambda/
(cd deploy/.work/lambda && zip -qr ../lambda.zip .)
export OMNY_LAMBDA_ZIP="$PWD/deploy/.work/lambda.zip"

cd deploy
npm ci
pulumi login "s3://$OMNY_PULUMI_STATE_BUCKET"
pulumi stack init "$OMNY_PULUMI_STACK"    # first deployment only
pulumi config set database --secret      # prompt for the Npgsql connection string
pulumi config set originSecret --secret  # prompt for a high-entropy shared secret
npm run plan
npm run deploy
```

Set optional encrypted Pulumi config `tenants` to a JSON object keyed by public domain, with an `id` and optionally `issuer` and `audience` per entry. The default maps the public domain to the sample tenant. CloudFront overwrites the tenant header, injects the origin credential, and disables caching for API paths. Configure the public DNS name to point to the `dnsTarget` output.

Publish Blazor static files and deploy them to the Pages project:

```sh
dotnet publish samples/Blazor -c Release
npx wrangler pages deploy samples/Blazor/bin/Release/net10.0/publish/wwwroot --project-name "$OMNY_PAGES_PROJECT" --branch main
```

Run the PostgreSQL migration project with `OMNY_DB_NAME=visits`, `OMNY_DB_SCRIPTS` set to the absolute path to `samples/Api/migrations`, and `OMNY_DATABASE` supplied by the release environment. Add `OMNY_POSTGRES_ADMIN` to create the database when needed. Provisioning VPCs, production cache resources, and automatic release migrations are follow-up work.

## Cloudflare target

Set `OMNY_DEPLOY_TARGET=cloudflare`, `OMNY_D1_DATABASE`, `OMNY_PUBLIC_DOMAIN`, and `CLOUDFLARE_ZONE_ID`, alongside the Pages and state backend settings. First deploy without `OMNY_WORKER_NAME` to provision Pages and D1. Deploy the published Blazor files as above.

Make a deployment copy of the Worker's Wrangler configuration beside the sample configuration. Replace the D1 placeholder ID with the `databaseId` stack output, set its database name to `OMNY_D1_DATABASE`, set the Worker name, and set `OMNY_TENANT_DOMAIN` to the public domain. Apply migrations with `wrangler d1 migrations apply DB --remote --config <deployment-config>` and deploy with `wrangler deploy --config <deployment-config>`. Set `OMNY_WORKER_NAME` to that deployed script name and run Pulumi again to add the Worker routes. Keep credentials in provider configuration rather than Wrangler vars.

These deployment definitions are intended for preview and iteration. No live cloud deployment has been performed for the sample.
