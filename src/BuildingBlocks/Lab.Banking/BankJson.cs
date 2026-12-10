using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lab.Banking;

/// <summary>One serializer setting for everything that crosses the wire between us and a bank, so a webhook is signed and checked over the same bytes.</summary>
public static class BankJson
{
    public static readonly JsonSerializerOptions Options = Build();

    private static JsonSerializerOptions Build()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
