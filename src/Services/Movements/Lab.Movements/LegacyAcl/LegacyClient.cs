using System.Net;
using System.Net.Http.Json;

namespace Lab.Movements.LegacyAcl;

public sealed record LegacyWriteOutcome(HttpStatusCode Status, LegacyRetornoTransferencia? Retorno);

/// <summary>The only code in the Movements service that talks to the monolith, over its two native routes.</summary>
public sealed class LegacyClient(HttpClient http)
{
    public const string ApiKeyHeader = "X-Legacy-Key";

    public async Task<LegacyExportacao> ExportAsync(string tenant, CancellationToken ct)
    {
        var export = await http.GetFromJsonAsync<LegacyExportacao>(new Uri($"/legacy/export?empresa={Uri.EscapeDataString(tenant)}", UriKind.Relative), ct);
        return export ?? throw new LegacyTranslationException("The legacy export came back empty.");
    }

    public async Task<LegacyWriteOutcome> TransferAsync(LegacyPedidoTransferencia pedido, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("/legacy/transferir", UriKind.Relative), pedido, ct);
        if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
        {
            return new LegacyWriteOutcome(response.StatusCode, await response.Content.ReadFromJsonAsync<LegacyRetornoTransferencia>(ct));
        }

        return new LegacyWriteOutcome(response.StatusCode, null);
    }
}
