using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Omny.Core.Sql;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Omny.Core.Telemetry;

public static class OmnyTracing
{
    public static IServiceCollection AddOmnyTracing(this IServiceCollection services, string defaultServiceName)
    {
        services.AddOpenTelemetry().WithTracing(tracing =>
        {
            Configure(tracing, defaultServiceName);
            tracing.AddAspNetCoreInstrumentation(options => options.Filter = context =>
                !context.Request.Path.StartsWithSegments("/health") && !context.Request.Path.StartsWithSegments("/_omny"));
        });
        return services;
    }

    public static TracerProvider CreateOmnyTracer(string defaultServiceName) =>
        Configure(Sdk.CreateTracerProviderBuilder(), defaultServiceName).Build();

    private static TracerProviderBuilder Configure(TracerProviderBuilder tracing, string defaultServiceName)
    {
        var rawRate = Environment.GetEnvironmentVariable("OMNY_TRACE_SAMPLING_RATE") ?? "0.1";
        if (!double.TryParse(rawRate, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
            || !double.IsFinite(rate) || rate is < 0 or > 1)
            throw new InvalidOperationException("OMNY_TRACE_SAMPLING_RATE must be between 0 and 1.");

        tracing.ConfigureResource(resource => resource.AddService(
                Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") ?? defaultServiceName))
            .AddSource("Omny.*")
            .AddHttpClientInstrumentation()
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(rate)));

        var lambda = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"));
        // Lambda exports each span as it ends, so a request with many statements would wait for many exports.
        if (!lambda)
            tracing.AddSource(SqlTracing.ActivitySourceName);
        var tracesEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT");
        if (lambda || Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is not null || tracesEndpoint is not null)
        {
            tracing.AddOtlpExporter(options =>
            {
                // AddOtlpExporter reads only the variables shared by all signals.
                if (tracesEndpoint is not null)
                    options.Endpoint = new Uri(tracesEndpoint);
                if (lambda)
                    options.ExportProcessorType = ExportProcessorType.Simple;
            });
        }
        return tracing;
    }
}
