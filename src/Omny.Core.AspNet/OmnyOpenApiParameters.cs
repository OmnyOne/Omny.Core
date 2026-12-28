using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public sealed class OmnyOpenApiParameters : IOpenApiOperationTransformer
{
    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata.OfType<ApiOperation>().LastOrDefault();
        if (metadata is null)
            return;

        operation.OperationId = metadata.OperationId ?? operation.OperationId;
        var form = metadata.Parameters.Where(parameter => parameter.Source == ApiParameterSource.Form).ToArray();
        if (form.Length > 0)
        {
            var schema = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = new Dictionary<string, IOpenApiSchema>() };
            foreach (var field in form)
            {
                schema.Properties[field.Name] = await Schema(field, context, cancellationToken);
                if (field.Required)
                    (schema.Required ??= new HashSet<string>()).Add(field.Name);
            }
            operation.RequestBody = Body(form.Any(field => field.Required), form[0].ContentType!, schema);
        }

        foreach (var parameter in metadata.Parameters)
        {
            if (parameter.Source == ApiParameterSource.Form)
                continue;

            var schema = await Schema(parameter, context, cancellationToken);
            if (parameter.Source == ApiParameterSource.Body)
            {
                operation.RequestBody = Body(parameter.Required, parameter.ContentType!, schema, parameter.Description);
                continue;
            }

            var location = parameter.Source switch
            {
                ApiParameterSource.Route => ParameterLocation.Path,
                ApiParameterSource.Query => ParameterLocation.Query,
                ApiParameterSource.Header => ParameterLocation.Header,
                _ => throw new InvalidOperationException("Unsupported parameter source.")
            };
            var parameters = operation.Parameters ??= [];
            var existing = parameters.FirstOrDefault(item => item.In == location
                && string.Equals(item.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            var documented = new OpenApiParameter
            {
                Name = parameter.Name, In = location, Required = parameter.Required,
                Description = parameter.Description, Schema = schema
            };
            if (existing is not null)
                parameters.Remove(existing);
            parameters.Add(documented);
        }
    }

    private static async Task<OpenApiSchema> Schema(ApiParameter parameter, OpenApiOperationTransformerContext context,
        CancellationToken token)
    {
        var schema = await context.GetOrCreateSchemaAsync(parameter.Type, cancellationToken: token);
        if (parameter.Description is not null)
            schema.Description = parameter.Description;
        return schema;
    }

    private static OpenApiRequestBody Body(bool required, string contentType, IOpenApiSchema schema, string? description = null) =>
        new()
        {
            Required = required,
            Description = description,
            Content = new Dictionary<string, OpenApiMediaType> { [contentType] = new() { Schema = schema } }
        };
}
