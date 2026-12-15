using System.Text.Json.Serialization;

namespace Lab.Movements.LegacyAcl;

/// <summary>
/// The legacy wire format, copied here on purpose instead of referenced: the Movements context owns its view of the monolith's
/// tables, so a change on the legacy side breaks this layer and nothing behind it.
/// </summary>
public sealed record LegacyConta(
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA")] string NrConta,
    [property: JsonPropertyName("NM_TITULAR")] string NmTitular);

public sealed record LegacyMovimento(
    [property: JsonPropertyName("NR_SEQ")] long NrSeq,
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA")] string NrConta,
    [property: JsonPropertyName("DT_MOV")] string DtMov,
    [property: JsonPropertyName("TP_MOV")] string TpMov,
    [property: JsonPropertyName("VL_MOV")] string VlMov,
    [property: JsonPropertyName("DS_HISTORICO")] string DsHistorico,
    [property: JsonPropertyName("ID_TRANSF")] string? IdTransf);

public sealed record LegacyTransferencia(
    [property: JsonPropertyName("ID_TRANSF")] string IdTransf,
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA_ORIG")] string NrContaOrig,
    [property: JsonPropertyName("NR_CONTA_DEST")] string NrContaDest,
    [property: JsonPropertyName("VL")] string Vl,
    [property: JsonPropertyName("DT_MOV")] string DtMov,
    [property: JsonPropertyName("CH_IDEMP")] string ChIdemp);

public sealed record LegacyExportacao(
    [property: JsonPropertyName("CONTAS")] IReadOnlyList<LegacyConta> Contas,
    [property: JsonPropertyName("MOVIMENTOS")] IReadOnlyList<LegacyMovimento> Movimentos,
    [property: JsonPropertyName("TRANSFERENCIAS")] IReadOnlyList<LegacyTransferencia> Transferencias);

public sealed record LegacyPedidoTransferencia(
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA_ORIG")] string NrContaOrig,
    [property: JsonPropertyName("NR_CONTA_DEST")] string NrContaDest,
    [property: JsonPropertyName("VL")] string Vl,
    [property: JsonPropertyName("DS_HISTORICO")] string? DsHistorico,
    [property: JsonPropertyName("CH_IDEMP")] string ChIdemp);

public sealed record LegacyRetornoTransferencia(
    [property: JsonPropertyName("TRANSFERENCIA")] LegacyTransferencia Transferencia,
    [property: JsonPropertyName("MOVIMENTOS")] IReadOnlyList<LegacyMovimento> Movimentos);
