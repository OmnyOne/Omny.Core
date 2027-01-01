using Omny.Core.Forms;

namespace Omny.Core.Forms.Blazor;

internal static class FieldNames
{
    public static string For(string type) => type switch
    {
        FormFieldTypes.ShortText => "Short text",
        FormFieldTypes.LongText => "Long text",
        FormFieldTypes.Checkbox => "Checkbox",
        FormFieldTypes.Select => "Dropdown",
        FormFieldTypes.Content => "Read-only text",
        _ => type
    };
}
