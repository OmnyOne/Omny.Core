import { createServer } from "node:http";
import { gunzipSync } from "node:zlib";
import { decodeTraceExport } from "./otlp.mjs";

/** Receives OTLP/HTTP traces on loopback and keeps every span in memory for the audit. */
export async function startCollector(port = 0) {
    let spans = [];
    let failure;
    const server = createServer((request, response) => {
        const chunks = [];
        request.on("data", chunk => chunks.push(chunk));
        request.on("end", () => {
            try {
                const body = Buffer.concat(chunks);
                for (const span of decodeTraceExport(request.headers["content-encoding"] === "gzip" ? gunzipSync(body) : body))
                    spans.push(span);
                response.writeHead(200, { "content-type": "application/x-protobuf" }).end();
            } catch (error) {
                failure ??= error;
                response.writeHead(400).end();
            }
        });
    });
    await new Promise((resolve, reject) => server.once("error", reject).listen(port, "127.0.0.1", resolve));

    return {
        endpoint: `http://127.0.0.1:${server.address().port}/v1/traces`,
        get spans() {
            if (failure) throw failure;
            return spans;
        },
        /** Waits until requests have finished exporting. Background polling never stops, so only request spans count. */
        async settle(quietMs = 2500, timeoutMs = 30_000) {
            const deadline = Date.now() + timeoutMs;
            let previous = -1;
            while (Date.now() < deadline) {
                const requests = spans.filter(span => span.kind === 2).length;
                if (requests === previous) return;
                previous = requests;
                await new Promise(resolve => setTimeout(resolve, quietMs));
            }
            throw new Error("Traces were still arriving when the audit timed out.");
        },
        reset() { spans = []; },
        close: () => new Promise(resolve => { server.close(resolve); server.closeAllConnections(); })
    };
}
