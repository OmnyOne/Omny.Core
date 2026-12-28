using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Omny.Core.Generators;
using Omny.Core.Web;

var source = """
    using System.Threading;
    using System.Threading.Tasks;
    using Omny.Core.Web;

    namespace Microsoft.AspNetCore.Authorization
    {
        public sealed class AuthorizeAttribute : System.Attribute { }
        public sealed class AllowAnonymousAttribute : System.Attribute { }
    }

    public sealed class TestApi
    {
        [WebApi(HttpMethod.Get, "/items/{id}", false, OperationId = "lookup")]
        public static ValueTask<ApiResponse> ById(ApiRequest request, CancellationToken token) =>
            ValueTask.FromResult(new ApiResponse(200, "ok"));

        [WebApi(HttpMethod.Get, "/items/{name}", false, OperationId = "lookup")]
        public static ValueTask<ApiResponse> ByName(ApiRequest request, CancellationToken token) =>
            ValueTask.FromResult(new ApiResponse(200, "ok"));

        [WebApi(HttpMethod.Get, "/unsupported", false)]
        public static ValueTask<ApiResponse> Unsupported(ApiRequest request, [FromQuery] Complex value,
            CancellationToken token) => ValueTask.FromResult(new ApiResponse(200, "ok"));

        [WebApi(HttpMethod.Get, "/authorize", true)]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public static ValueTask<ApiResponse> FrameworkAuthorize(ApiRequest request, CancellationToken token) =>
            ValueTask.FromResult(new ApiResponse(200, "ok"));

        [WebApi(HttpMethod.Get, "/anonymous", false)]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public static ValueTask<ApiResponse> FrameworkAllowAnonymous(ApiRequest request, CancellationToken token) =>
            ValueTask.FromResult(new ApiResponse(200, "ok"));
    }

    public sealed class Complex { }
    """;

var trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
var references = trustedAssemblies.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path))
    .Append(MetadataReference.CreateFromFile(typeof(ApiRequest).Assembly.Location));
var compilation = CSharpCompilation.Create("GeneratorFixture", [CSharpSyntaxTree.ParseText(source)], references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
GeneratorDriver driver = CSharpGeneratorDriver.Create(new RegistrationGenerator().AsSourceGenerator());
driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var generatorDiagnostics);
var ids = driver.GetRunResult().Diagnostics.Concat(generatorDiagnostics).Select(diagnostic => diagnostic.Id).ToHashSet();
foreach (var expected in new[] { "OMNY001", "OMNY002", "OMNY003", "OMNY004" })
    if (!ids.Contains(expected))
        throw new InvalidOperationException($"Expected {expected}, found {string.Join(", ", ids)}.");
var validSource = """
    using System.Threading;
    using System.Threading.Tasks;
    using Omny.Core.Web;
    public sealed class ValidApi
    {
        [WebApi(HttpMethod.Get, "/items/{id}", false, OperationId = "getItem")]
        public static ValueTask<ApiResponse> Get(ApiRequest request, CancellationToken token) =>
            ValueTask.FromResult(new ApiResponse(200, "ok"));
    }
    """;
var validCompilation = CSharpCompilation.Create("ValidGeneratorFixture", [CSharpSyntaxTree.ParseText(validSource)],
    references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
GeneratorDriver validDriver = CSharpGeneratorDriver.Create(new RegistrationGenerator().AsSourceGenerator());
validDriver = validDriver.RunGeneratorsAndUpdateCompilation(validCompilation, out _, out var validDiagnostics);
if (validDriver.GetRunResult().Diagnostics.Concat(validDiagnostics).Any(diagnostic =>
    diagnostic.Id is "OMNY001" or "OMNY002" or "OMNY003" or "OMNY004"))
    throw new InvalidOperationException("A valid API route produced an Omny analyzer diagnostic.");
Console.WriteLine("PASS route, OpenAPI, auth attribute, and unsupported parameter diagnostics");
