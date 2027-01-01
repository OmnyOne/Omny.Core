# Browser sessions and generated OpenAPI

## Shared authentication

The ASP.NET Core and Node samples validate OIDC bearer tokens against the tenant's configured issuer and audience. Each Aspire AppHost starts its configured local AWS-service emulator and creates a Cognito pool and test users. The current emulator adapter uses Floci. Pulumi creates an AWS Cognito pool, public OAuth client, and hosted domain by default, then configures the managed API to trust that pool and client. Per-tenant issuer and audience settings override these defaults. The TypeScript sample accepts `OMNY_TENANT_OIDC_JSON` keyed by tenant ID, with an `issuer` and an `audience` per entry. The sample Node verifier expects the discovery and signing keys to be served by the issuer's origin. In ASP.NET Core, discovery and signing-key retrieval use the same named `omny-oidc` client as token operations so local emulator connection routing and explicit loopback TLS settings apply consistently.

ASP.NET Core hosts expose `GET /auth/oidc/login?returnUrl=/path`, `GET /auth/oidc/callback`, and `GET /auth/oidc/logout`. Login uses authorization code with S256 PKCE and an HttpOnly, Secure, Lax state cookie. The callback checks state, redeems the code, validates the access token against the tenant's issuer/client, and creates a server-side session before redirecting to a same-origin path. Configure `OMNY_OIDC_CLIENT_ID`, `OMNY_OIDC_CALLBACK_URL`, `OMNY_OIDC_LOGIN_URL`, and `OMNY_OIDC_LOGOUT_URL` through the host or AppHost; a confidential client may also set `OMNY_OIDC_CLIENT_SECRET`. The defaults are resolved per tenant, with explicit tenant OIDC settings taking precedence.

Both runtimes use the `omny_auth_sessions` table and PostgreSQL functions from migrations `005_auth_sessions.sql` and `007_revoke_auth_sessions.sql`. The session cookie is `__Host-omny_session`, with `Secure`, `HttpOnly`, `SameSite=Strict`, and `Path=/`. It contains a random opaque token. The database stores its SHA-256 digest and binds it to the tenant ID, normalized domain, issuer, and subject. Session roles are resolved using the existing tenant authorization policy when required. An explicitly supplied bearer token takes precedence over the cookie.

| Action | ASP.NET Core | TypeScript |
| --- | --- | --- |
| Exchange a validated bearer token for a cookie | `POST /auth/session` | `POST /api/sample/session` |
| Inspect the session | `GET /auth/session` | `GET /api/sample/session` |
| Refresh and replace the cookie | `POST /auth/session/refresh` | `POST /api/sample/session/refresh` |
| Revoke the session and clear the cookie | `DELETE /auth/session` | `DELETE /api/sample/session` |
| Revoke all sessions for the signed-in subject on this tenant domain | `DELETE /auth/sessions` | `DELETE /api/sample/sessions` |

The ASP.NET Core BFF keeps its random session token in the shared PostgreSQL session store. When Cognito returns a refresh token, the callback places it in a separate `__Secure-omny_oidc_refresh` cookie with `Secure`, `HttpOnly`, `SameSite=Strict`, and `Path=/auth`; the cookie payload is bound to the opaque session token. `POST /auth/session/refresh` refreshes and validates the provider identity, then atomically rotates the application session and updates the provider refresh cookie. `GET /auth/oidc/logout` revokes the provider refresh token when supported, removes the local session, clears both cookies, and redirects to the provider's hosted logout URL. `DELETE /auth/session` also removes the local session and attempts provider-token revocation. A provider revocation failure does not prevent local logout.

The browser session may be idle for 30 minutes and lasts up to eight hours from creation. Serialize browser refresh requests and treat a 401 during refresh as a signal to sign in again. The session remains bound to the same validated issuer and subject. C# and TypeScript use the same PostgreSQL session contract and revocation functions. The Blazor and React samples expose sign-in and sign-out links backed by the BFF routes. Browser tests exercise managed login, the real ASP.NET Core callback, provider refresh, application-session rotation, UI state, and hosted logout against the local Cognito emulator. Scheduled session cleanup remains open. The PostgreSQL store exposes `CleanupExpiredAsync` for removing a bounded batch of expired rows. Invoke it repeatedly from a trusted scheduled job until it returns zero.

Cookie-authenticated writes, session exchange, refresh, and logout require an exact same-origin `Origin` and the custom `X-Omny-CSRF: 1` header. If sent, Fetch Metadata must also identify a same-origin request. Keep cookie-authenticated endpoints same-origin and avoid permitting that header through cross-origin CORS. Serve production traffic over HTTPS and preserve the original domain at the trusted gateway. The Aspire test fixture supports loopback HTTP for localhost development. When a local emulator exposes an HTTPS issuer with a development certificate that is not trusted inside a container, `OMNY_OIDC_ALLOW_LOOPBACK_TLS=true` allows the ASP.NET Core OIDC client to accept a certificate only when the requested issuer hostname is `localhost` or a loopback IP address. This option is disabled by default and must not be enabled for production issuers. `OMNY_OIDC_CONNECT_HOST` can independently route the socket to a container-reachable host while preserving the issuer hostname for TLS and HTTP identity checks. [OWASP CSRF prevention guidance](https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html)

## Portable API parameters

The source generator accepts `ApiRequest`, optional annotated parameters, and `CancellationToken` on a `[WebApi]` method. Use Omny's `[FromRoute]`, `[FromQuery]`, `[FromHeader]`, `[FromForm]`, and `[FromBody]` attributes and the standard `[Description]` parameter attribute. Scalar parameters can use strings or `IParsable<T>` types. Form binding accepts URL-encoded fields. A string body is read as text. For a typed JSON body, set `FromBody.JsonContext` to a source-generated JSON context containing that type. Parameter names default to the C# name and can be overridden for route, query, header, and form fields.

Use the optional `Title`, `Description`, and `OperationId` properties on `[WebApi]` for operation metadata. The generator emits binding code and portable metadata. The ASP.NET Core adapter attaches that metadata to the Minimal API endpoint. The application library uses only Omny's types and the shared .NET types. [ASP.NET Core OpenAPI metadata](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/include-metadata?view=aspnetcore-10.0)

The development sample registers `OmnyOpenApiParameters` with `AddOpenApi` and serves the document with `MapOpenApi`. With the Aspire gateway on port 5080, fetch it with:

```sh
curl --fail http://localhost:5080/api/openapi/v1.json -o omny-openapi.json
```

The visit-book document includes the receipt's path parameter, an optional list limit, and the visit submission's text body. The sample generates the document at runtime. Native hosts can use the same generated handlers without enabling document generation. [Generate an OpenAPI document in ASP.NET Core](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0)
