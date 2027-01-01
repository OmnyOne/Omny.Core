using Amazon.Lambda.APIGatewayEvents;
using System.Text.Json.Serialization;

namespace Omny.Core.AspNet;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyRequest))]
[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyResponse))]
public partial class OmnyLambdaHttpApiJsonSerializerContext : JsonSerializerContext;
