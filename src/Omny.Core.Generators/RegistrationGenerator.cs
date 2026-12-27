using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Omny.Core.Generators;

[Generator]
public sealed class RegistrationGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidHandler = new(
        "OMNY001", "Unsupported Omny handler", "{0}", "Omny", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        Register(context, "Omny.Core.Web.WebApiAttribute", "Endpoints");
        Register(context, "Omny.Core.Events.EventHandlerAttribute", "Events");
    }

    private static void Register(IncrementalGeneratorInitializationContext context, string attribute, string kind)
    {
        var methods = context.SyntaxProvider.ForAttributeWithMetadataName(attribute,
            static (node, _) => node is MethodDeclarationSyntax,
            static (attributeContext, _) => ((IMethodSymbol)attributeContext.TargetSymbol, attributeContext.Attributes));
        context.RegisterSourceOutput(methods.Collect(), (output, entries) => Emit(output, entries, kind));
    }

    private static void Emit(SourceProductionContext output,
        ImmutableArray<(IMethodSymbol Method, ImmutableArray<AttributeData> Attributes)> entries, string kind)
    {
        foreach (var group in entries.GroupBy(entry => entry.Method.ContainingType.ToDisplayString()))
        {
            var type = group.First().Method.ContainingType;
            var methods = new StringBuilder();
            var durable = new StringBuilder();
            foreach (var (method, attributes) in group)
            {
                if (!Validate(output, method, kind))
                    continue;

                var receiver = method.IsStatic ? Qualified(type) : "handler";
                var target = $"{receiver}.@{method.Name}";
                foreach (var attribute in attributes)
                {
                    if (kind == "Events")
                    {
                        var payload = method.Parameters[0].Type;
                        var eventName = (string?)payload.GetAttributes().Single(item =>
                            item.AttributeClass?.ToDisplayString() == "Omny.Core.Events.OmnyEventAttribute").ConstructorArguments[0].Value;
                        if (string.IsNullOrWhiteSpace(eventName))
                        {
                            output.ReportDiagnostic(Diagnostic.Create(InvalidHandler, method.Locations[0], "The event name is required."));
                            continue;
                        }

                        var deliveryHandler = target;
                        if (method.Parameters.Length == 2)
                        {
                            methods.AppendLine($"        registry.Subscribe<{Qualified(payload)}>({target});");
                            deliveryHandler = $"(message, _, token) => {target}(message, token)";
                        }
                        durable.AppendLine($"        registry.Subscribe<{Qualified(payload)}>({SymbolDisplay.FormatLiteral(eventName!, true)}, {deliveryHandler});");
                        continue;
                    }

                    var args = attribute.ConstructorArguments;
                    var route = (string?)args[1].Value ?? "";
                    var verb = Convert.ToInt32(args[0].Value);
                    if (!route.StartsWith("/", StringComparison.Ordinal) || verb is < 1 or > 31)
                    {
                        output.ReportDiagnostic(Diagnostic.Create(InvalidHandler, method.Locations[0],
                            "WebApi must specify a route starting with / and supported HTTP methods."));
                        continue;
                    }

                    var requireAuthorization = (bool)args[2].Value! ? "true" : "false";
                    methods.AppendLine($"        registry.Map({SymbolDisplay.FormatLiteral(route, true)}, (global::Omny.Core.Web.HttpMethod){verb}, {requireAuthorization}, {target});");
                }
            }

            if (methods.Length == 0 && durable.Length == 0)
                continue;

            var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : $"namespace {type.ContainingNamespace.ToDisplayString()};";
            var registry = kind == "Events" ? "global::Omny.Core.Events.InProcessEvents" : "global::Omny.Core.Web.IHttpEndpoints";
            var visibility = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
            var parameter = group.All(entry => entry.Method.IsStatic) ? "" : $", {Qualified(type)} handler";
            var registrations = new StringBuilder();
            if (methods.Length > 0)
                registrations.Append(Registration("Map", registry, parameter, methods));
            if (durable.Length > 0)
                registrations.Append(Registration("MapDurable", "global::Omny.Core.Events.DurableEventHandlers", parameter, durable));
            output.AddSource($"{group.Key}.Omny{kind}.g.cs", $$"""
                // <auto-generated/>
                {{ns}}
                {{visibility}} static class {{type.Name}}Omny{{kind}}
                {
                {{registrations}}
                }
                """);
        }
    }

    private static string Registration(string name, string registry, string parameter, StringBuilder methods) =>
        $"    public static void {name}({registry} registry{parameter})\n    {{\n{methods}    }}\n";

    private static bool Validate(SourceProductionContext output, IMethodSymbol method, string kind)
    {
        var type = method.ContainingType;
        var parameters = method.Parameters;
        var common = method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            && !method.IsGenericMethod && !type.IsGenericType && type.ContainingType is null && !type.IsFileLocal
            && parameters.Length is 2 or 3 && parameters.All(parameter => parameter.RefKind == RefKind.None)
            && Qualified(parameters[parameters.Length - 1].Type) == "global::System.Threading.CancellationToken";
        var valid = common && (kind == "Events"
            ? (parameters.Length == 2 || Qualified(parameters[1].Type) == "global::Omny.Core.Events.EventDelivery")
              && Qualified(method.ReturnType) == "global::System.Threading.Tasks.ValueTask"
              && parameters[0].Type.GetAttributes().Any(attribute =>
                    attribute.AttributeClass?.ToDisplayString() == "Omny.Core.Events.OmnyEventAttribute")
            : parameters.Length == 2 && Qualified(parameters[0].Type) == "global::Omny.Core.Web.ApiRequest"
              && Qualified(method.ReturnType) == "global::System.Threading.Tasks.ValueTask<global::Omny.Core.Web.ApiResponse>");
        if (!valid)
            output.ReportDiagnostic(Diagnostic.Create(InvalidHandler, method.Locations[0], kind == "Events"
                ? "Use an accessible, non-generic ValueTask handler accepting an [OmnyEvent], optional EventDelivery, and CancellationToken."
                : "Use an accessible, non-generic ValueTask<ApiResponse> handler accepting ApiRequest and CancellationToken."));
        return valid;
    }

    private static string Qualified(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}
