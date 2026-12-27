using System.Diagnostics.CodeAnalysis;

namespace Omny.Core.Web;

public interface IApiMapper
{
    [RequiresUnreferencedCode("Legacy handler binding inspects endpoint metadata at runtime. Use IHttpEndpoints and generated registrations.")]
    [RequiresDynamicCode("Legacy handler binding may generate request delegates at runtime. Use IHttpEndpoints and generated registrations.")]
    public void Map(Delegate handler);
}
