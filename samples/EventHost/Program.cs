using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SQS;
using Omny.Core.Events.Lambda;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql.Dapper;
using Omny.Core.Telemetry;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

var primary = Environment.GetEnvironmentVariable("OMNY_DATABASE")
    ?? throw new InvalidOperationException("OMNY_DATABASE is required.");
var overrides = JsonSerializer.Deserialize(Environment.GetEnvironmentVariable("OMNY_TENANT_DATABASES_JSON") ?? "{}",
    DatabaseJson.Default.DictionaryStringString) ?? new();
var databases = new TenantDatabases(primary, (tenant, _) => ValueTask.FromResult(overrides.GetValueOrDefault(tenant.Id)));
var statements = new VisitStatements();
var recoveryDatabases = new[] { new Tenant("") }.Concat(overrides.DistinctBy(entry => entry.Value, StringComparer.Ordinal)
    .Where(entry => !string.Equals(entry.Value, primary, StringComparison.Ordinal)).Select(entry => new Tenant(entry.Key))).ToArray();
var consumer = LambdaEvents.ConfiguredConsumer ?? "default";
using var tracer = OmnyTracing.CreateOmnyTracer($"omny-event-{consumer}");
using var sqs = new AmazonSQSClient();
await new LambdaEvents(new PostgresEvents(new PostgresSql(databases)), SqsEvents.FromEnvironment(sqs), recoveryDatabases,
    session => VisitEvents.Register(session, statements), consumer).RunAsync();

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class DatabaseJson : JsonSerializerContext;
