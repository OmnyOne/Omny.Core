import { WASIShim } from "@bytecodealliance/preview2-shim/instantiation";
import { instantiate, type ImportObject, type Root } from "../dist/component/api.js";
import { getCoreModule } from "../dist/core-modules";

let component: Root | undefined;
function getComponent(): Root {
  if (component) return component;
  // Initialize lazily inside a request, where Workers permits clocks and random APIs.
  // Jco's generated declaration uses versioned import names, while its JS uses bare names.
  const imports = new WASIShim().getImportObject() as unknown as ImportObject;
  return component ??= instantiate(getCoreModule, imports);
}

/** Calls the typed componentize-dotnet export. All routing and handlers execute inside WASM. */
export async function handleWasmRequest(request: Request): Promise<Response> {
  const headers: { name: string; values: string[] }[] = [];
  request.headers.forEach((value, name) => { headers.push({ name, values: [value] }); });
  const body = request.body === null ? new Uint8Array(0) : new Uint8Array(await request.arrayBuffer());
  const response = getComponent().httpApi.handle({ method: request.method, url: request.url, headers, body });
  const responseHeaders = new Headers();
  for (const { name, values } of response.headers) {
    for (const value of values) responseHeaders.append(name, value);
  }
  const noBody = request.method === "HEAD" || [204, 205, 304].includes(response.status);
  return new Response(noBody ? null : response.body, { status: response.status, headers: responseHeaders });
}

export default {
  async fetch(request: Request): Promise<Response> {
    try {
      return await handleWasmRequest(request);
    } catch (error) {
      // Reinitialize after a WASM trap; ordinary application errors are returned by the C# export.
      component = undefined;
      console.error("WASM API request failed", error);
      return Response.json({ error: "Internal server error" }, { status: 500 });
    }
  },
} satisfies ExportedHandler;
