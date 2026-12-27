# Omny.Core

Omny maps methods annotated with `WebApiAttribute` through an `IApiMapper`. The solution now includes a standalone HTTP router and a C# WebAssembly API hosted by a TypeScript Cloudflare Worker.

| Project | Purpose |
| --- | --- |
| `Omny.Core.Routing` | A routing tree without an ASP.NET Core dependency; accepts `HttpRequestMessage` and returns `HttpResponseMessage`. |
| `Omny.Core.WebAssembly` | Typed HTTP request/response adapter for WebAssembly exports. |
| `Omny.Core.Samples.WebAssembly` | C# sample API compiled with componentize-dotnet and NativeAOT-LLVM. |
| `Omny.Core.Samples.CloudflareWorker` | TypeScript Worker, build-time component adaptation, and Miniflare integration tests. |

```csharp
using System.Net.Http;
using Omny.Core.Routing;

var routes = new RouteTree();
routes.MapGet("/hello/{name=world}", (string name) => $"Hello, {name}!");
routes.MapGet("/add/{a:int}/{b:int}", (int a, int b) => new { sum = a + b });

using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/add/20/22");
using var response = await routes.HandleAsync(request);
// 200, application/json, {"sum":42}
```

`routes.Map(apiInstance)` from `Omny.Core` also discovers existing `WebApiAttribute` methods, like the ASP.NET integration. `MapMethods` accepts arbitrary HTTP method names. `MapHandler` accepts a `Func<RouteContext, ValueTask<HttpResponseMessage>>` for explicit request handling.

Supported template forms include `/literal`, `/{name}`, `/{id:int}`, `/{id:int:min(1)}`, `/{name=world}`, `/{id?}`, `/{*path}`, `/{**path}`, `/v{version}`, and `/{name}.{ext?}`. Matching is case-insensitive, prefers literals over complex segments over parameters over catch-alls, and backtracks across branches when needed. Complex segments match delimiters from right to left. Values are percent-decoded after path splitting; query strings do not affect route matching. Trailing slashes are accepted. Constraints are ignored, including regex constraints: they do not validate values or affect precedence. Conversion to a handler's argument types still applies, so a nonnumeric value bound to `int` produces 400.

Optional/default whole segments must trail required segments. Catch-alls must be last. Duplicate structurally equivalent routes for the same method, repeated parameter names, malformed braces, and adjacent parameters without a literal separator are rejected. This is a supported subset of ASP.NET template syntax, not its entire routing framework: there are no route groups, DI/model binding, endpoint filters, or constraint enforcement. Complex optional parameters must end their segment and follow a dot.

Delegate arguments bind by name from route values first, then query values. Scalar conversion supports strings, primitive types, GUIDs, and enums. Missing arguments use C# defaults or nullable value types; other missing/invalid arguments produce 400. `HttpRequestMessage`, `RouteContext`, and `CancellationToken` are injected. Delegates can return strings (plain text), objects (JSON), `HttpResponseMessage`, `Task<T>`, or `ValueTask<T>`. Empty results produce 204. Read request bodies through the injected request. Handler exceptions propagate to the host, where the Worker converts them to a generic 500.

Unmatched paths produce 404. Paths with no matching method produce 405 and `Allow`. HEAD falls back to GET with its response body suppressed. Attributed routes requiring authorization return 401 unless `AuthorizeAsync` is configured and approves the request; explicitly mapped routes are public by default. Register routes and configure authorization before serving requests.

## Build and run locally

Use Node.js 22 or later and Docker with Linux container support on macOS/ARM64. The build script automatically uses a pinned .NET 10 Linux x64 SDK container on these platforms. componentize-dotnet downloads its compiler and WASI SDK dependencies; no `wasi-experimental` workload or manually installed WASI SDK is needed.

On Linux x64 and Windows x64, the script uses a local .NET 10 SDK by default. Set `OMNY_WASM_BUILD=docker` to use the container there too, or `DOTNET=/path/to/dotnet` to select a native SDK. Docker Desktop must be running when the container build is selected. Build caches are stored in the ignored Worker `.build-cache` directory.

```sh
# Portable libraries and routing tests; requires a local .NET 10 SDK.
dotnet build src/Omny.Core.slnx -p:PortableBuild=true
dotnet run --project tests/Omny.Core.Routing.Tests

cd src/Omny.Core.Samples.CloudflareWorker
npm ci
npm test
npm run dev
```

`npm test` builds the NativeAOT component, adapts it with Jco, bundles TypeScript, checks types, and exercises the compiled code in Miniflare/workerd. `npm run dev` serves it at `http://127.0.0.1:8787`. Every request is forwarded to WASM, including unknown routes and unsupported methods.

```sh
curl http://127.0.0.1:8787/api/hello
curl http://127.0.0.1:8787/api/hello/Ada
curl http://127.0.0.1:8787/api/add/20/22
curl 'http://127.0.0.1:8787/api/greet/Ada?greeting=Welcome'
curl -X POST -H 'Content-Type: application/octet-stream' --data-binary 'hello' http://127.0.0.1:8787/api/echo
curl http://127.0.0.1:8787/api/files/a/b.txt
curl http://127.0.0.1:8787/api/counter
```

`PortableBuild=true` builds the sample as a desktop class library without WIT generation or NativeAOT compilation. The Worker build performs the actual component build. The componentize-dotnet SDK automatically publishes after `dotnet build`; the script uses this supported path rather than `dotnet publish`.

## WebAssembly interface

[componentize-dotnet](https://github.com/bytecodealliance/componentize-dotnet) compiles the sample to a component exposing the typed `omny:core/http-api@0.1.0` interface. `component.wit` defines `handle(request) -> response`, with method, URL, headers, status, and raw byte bodies. Generated C# bindings call `WasmHttpApplication.HandleAsync(WasmHttpRequest)`, which constructs an `HttpRequestMessage`, invokes the router, and captures its `HttpResponseMessage`.

The TypeScript binding has this shape:

```ts
const response = component.httpApi.handle({
  method: "POST",
  url: "https://example.com/api/echo",
  headers: [{ name: "content-type", values: ["application/octet-stream"] }],
  body: new Uint8Array([0, 255, 128]),
});
// { status: 200, headers: [...], body: Uint8Array([0, 255, 128]) }
```

`handleWasmRequest(Request): Promise<Response>` adapts Fetch requests and responses to this interface. Bodies cross the component boundary as bytes, without JSON/base64 transport or stdin/stdout. The optional `WasmHttpApplication.HandleAsync(string)` JSON adapter remains available for portable consumers.

The Worker lazily initializes one component per isolate and reuses it across requests. `/api/counter` demonstrates application state surviving calls. A trapped instance is discarded; managed handler exceptions become a generic 500 response. Headers support multiple values, and HEAD/204/205/304 responses omit their bodies.

The build uses [Jco's custom instantiation output](https://bytecodealliance.github.io/jco/transpiling.html) to generate core modules and JavaScript bindings, then generates static WASM imports. This meets [Workers' precompiled-module requirement](https://developers.cloudflare.com/workers/runtime-apis/webassembly/). Miniflare uses an explicit module manifest; Wrangler bundles the same modules for deployment.

The sample uses static `MapHandler` callbacks and source-generated JSON metadata so NativeAOT can trim unused reflection code. The portable router also supports reflected delegates and attributed methods, but those APIs require additional preservation and JSON metadata for arbitrary types under trimming/AOT; the exported sample intentionally uses explicit callbacks.

The WIT export is synchronous. Handlers and response content must complete synchronously; completed Tasks/ValueTasks work. Incomplete operations return 501. Network I/O, background work, threads, and streaming need additional host integration. The portable router supports normal asynchronous handlers. HTTP bodies are currently buffered. The componentize-dotnet SDK and LLVM compiler are experimental and pinned to `0.8.0-preview00011` and `10.0.0-rc.1.26306.1` respectively. Local tests do not establish production CPU or memory limits.

The verified Wrangler bundle is approximately 11.9 MiB uncompressed (3.3 MiB gzip), compared with 25.8 MiB (9.3 MiB gzip) for the previous Mono command host.

`npm run deploy` builds and publishes using your Cloudflare credentials. `npx wrangler deploy --dry-run` validates the upload bundle without publishing.
