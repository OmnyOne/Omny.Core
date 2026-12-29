# Browser sessions and generated OpenAPI

## Shared authentication

The ASP.NET Core and Node samples validate OIDC bearer tokens against the tenant's configured issuer and audience. Each Aspire AppHost starts Floci and creates a local Cognito pool and test users; browser tests use its managed-login page with authorization code and PKCE. Deployed Pulumi stacks create an AWS Cognito pool, public OAuth client, and hosted domain by default, then set `OMNY_DEFAULT_OIDC_ISSUER` and `OMNY_DEFAULT_OIDC_AUDIENCE` on the managed API. Per-tenant issuer and audience settings override these defaults. The TypeScript sample accepts `OMNY_TENANT_OIDC_JSON` keyed by tenant ID, with an `issuer` and an `audience` per entry. The sample Node verifier expects the discovery and signing keys to be served by the issuer's origin.

Both runtimes use the `omny_auth_sessions` table and PostgreSQL functions from migrations `005_auth_sessions.sql` and `007_revoke_auth_sessions.sql`. The session cookie is `__Host-omny_session`, with `Secure`, `HttpOnly`, `SameSite=Strict`, and `Path=/`. It contains a random opaque token. The database stores its SHA-256 digest and binds it to the tenant ID, normalized domain, issuer, and subject. Session roles are resolved using the existing tenant authorization policy when required. An explicitly supplied bearer token takes precedence over the cookie.

| Action | ASP.NET Core | TypeScript |
| --- | --- | --- |
| Exchange a validated bearer token for a cookie | `POST /auth/session` | `POST /api/sample/session` |
| Inspect the session | `GET /auth/session` | `GET /api/sample/session` |
| Refresh and replace the cookie | `POST /auth/session/refresh` | `POST /api/sample/session/refresh` |
| Revoke the session and clear the cookie | `DELETE /auth/session` | `DELETE /api/sample/session` |
| Revoke all sessions for the signed-in subject on this tenant domain | `DELETE /auth/sessions` | `DELETE /api/sample/sessions` |

Refresh atomically replaces the browser session token. The old token stops authenticating as soon as the database update commits. A session may be idle for 30 minutes and lasts up to eight hours from creation. Clients can refresh before the idle deadline. Serialize browser refresh requests and treat a 401 during refresh as a signal to check the current session or sign in again. The session outlives the original access token within those bounds. The plural logout endpoints revoke sessions for the authenticated issuer/subject within the current tenant and domain; C# and TypeScript use the same PostgreSQL function. A production authorization-code callback/BFF, provider refresh-token storage and rotation, Cognito logout/revocation propagation, scheduled session cleanup, and frontend sign-in controls are still open. The local Playwright flow validates Cognito code and PKCE, then presents the access token to the session endpoints; it does not exercise the production callback. The PostgreSQL store exposes `CleanupExpiredAsync` for removing a bounded batch of expired rows. Invoke it repeatedly from a trusted scheduled job until it returns zero.

Cookie-authenticated writes, session exchange, refresh, and logout require an exact same-origin `Origin` and the custom `X-Omny-CSRF: 1` header. If sent, Fetch Metadata must also identify a same-origin request. Keep cookie-authenticated endpoints same-origin and avoid permitting that header through cross-origin CORS. Serve production traffic over HTTPS and preserve the original domain at the trusted gateway. The Aspire test fixture supports loopback HTTP for localhost development. [OWASP CSRF prevention guidance](https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html)

## Portable API parameters

The source generator accepts `ApiRequest`, optional annotated parameters, and `CancellationToken` on a `[WebApi]` method. Use Omny's `[FromRoute]`, `[FromQuery]`, `[FromHeader]`, `[FromForm]`, and `[FromBody]` attributes and the standard `[Description]` parameter attribute. Scalar parameters can use strings or `IParsable<T>` types. Form binding accepts URL-encoded fields. A string body is read as text. For a typed JSON body, set `FromBody.JsonContext` to a source-generated JSON context containing that type. Parameter names default to the C# name and can be overridden for route, query, header, and form fields.

Use the optional `Title`, `Description`, and `OperationId` properties on `[WebApi]` for operation metadata. The generator emits binding code and portable metadata. The ASP.NET Core adapter attaches that metadata to the Minimal API endpoint. The application library uses only Omny's types and the shared .NET types. [ASP.NET Core OpenAPI metadata](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/include-metadata?view=aspnetcore-10.0)

The development sample registers `OmnyOpenApiParameters` with `AddOpenApi` and serves the document with `MapOpenApi`. With the Aspire gateway on port 5080, fetch it with:

```sh
curl --fail http://localhost:5080/api/openapi/v1.json -o omny-openapi.json
```

The visit-book document includes the receipt's path parameter, an optional list limit, and the visit submission's text body. The sample generates the document at runtime. Native hosts can use the same generated handlers without enabling document generation. [Generate an OpenAPI document in ASP.NET Core](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0)
