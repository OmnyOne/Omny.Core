import { trace, SpanKind, SpanStatusCode } from "@opentelemetry/api";
import { OTLPTraceExporter } from "@opentelemetry/exporter-trace-otlp-proto";
import { resourceFromAttributes } from "@opentelemetry/resources";
import { BatchSpanProcessor, NodeTracerProvider, ParentBasedSampler, TraceIdRatioBasedSampler } from "@opentelemetry/sdk-trace-node";

const rate = Number(process.env.OMNY_TRACE_SAMPLING_RATE ?? "0.1");
if (!Number.isFinite(rate) || rate < 0 || rate > 1) throw new Error("OMNY_TRACE_SAMPLING_RATE must be between 0 and 1.");
const endpoint = process.env.OTEL_EXPORTER_OTLP_TRACES_ENDPOINT;
const provider = new NodeTracerProvider({
    sampler: new ParentBasedSampler({ root: new TraceIdRatioBasedSampler(rate) }),
    resource: resourceFromAttributes({ "service.name": process.env.OTEL_SERVICE_NAME ?? "omny-typescript" }),
    spanProcessors: endpoint || process.env.OTEL_EXPORTER_OTLP_ENDPOINT
        ? [new BatchSpanProcessor(new OTLPTraceExporter(endpoint ? { url: endpoint } : {}))] : []
});
provider.register();
const tracer = trace.getTracer("Omny.TypeScript");

export async function traceRequest<T>(method: string, path: string, requestId: string, work: () => Promise<T>) {
    return tracer.startActiveSpan(`${method} ${path}`, {
        kind: SpanKind.SERVER,
        attributes: { "http.request.method": method, "url.path": path, "omny.request.id": requestId }
    }, async span => {
        try {
            return await work();
        } catch (error) {
            span.setStatus({ code: SpanStatusCode.ERROR });
            throw error;
        } finally {
            span.end();
        }
    });
}
