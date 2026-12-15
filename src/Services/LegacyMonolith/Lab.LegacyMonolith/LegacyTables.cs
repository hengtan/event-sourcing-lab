using System.Text.Json.Serialization;

namespace Lab.LegacyMonolith;

public sealed record TbConta(
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA")] string NrConta,
    [property: JsonPropertyName("NM_TITULAR")] string NmTitular);

public sealed record TbMovimento(
    [property: JsonPropertyName("NR_SEQ")] long NrSeq,
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA")] string NrConta,
    [property: JsonPropertyName("DT_MOV")] string DtMov,
    [property: JsonPropertyName("TP_MOV")] string TpMov,
    [property: JsonPropertyName("VL_MOV")] string VlMov,
    [property: JsonPropertyName("DS_HISTORICO")] string DsHistorico,
    [property: JsonPropertyName("ID_TRANSF")] string? IdTransf);

public sealed record TbTransferencia(
    [property: JsonPropertyName("ID_TRANSF")] string IdTransf,
    [property: JsonPropertyName("CD_EMPRESA")] string CdEmpresa,
    [property: JsonPropertyName("NR_CONTA_ORIG")] string NrContaOrig,
    [property: JsonPropertyName("NR_CONTA_DEST")] string NrContaDest,
    [property: JsonPropertyName("VL")] string Vl,
    [property: JsonPropertyName("DT_MOV")] string DtMov,
    [property: JsonPropertyName("CH_IDEMP")] string ChIdemp);

public sealed record PedidoTransferencia(
    [property: JsonPropertyName("CD_EMPRESA")] string? CdEmpresa,
    [property: JsonPropertyName("NR_CONTA_ORIG")] string? NrContaOrig,
    [property: JsonPropertyName("NR_CONTA_DEST")] string? NrContaDest,
    [property: JsonPropertyName("VL")] string? Vl,
    [property: JsonPropertyName("DS_HISTORICO")] string? DsHistorico,
    [property: JsonPropertyName("CH_IDEMP")] string? ChIdemp);

public sealed record RetornoTransferencia(
    [property: JsonPropertyName("TRANSFERENCIA")] TbTransferencia Transferencia,
    [property: JsonPropertyName("MOVIMENTOS")] IReadOnlyList<TbMovimento> Movimentos);

public sealed record Exportacao(
    [property: JsonPropertyName("CONTAS")] IReadOnlyList<TbConta> Contas,
    [property: JsonPropertyName("MOVIMENTOS")] IReadOnlyList<TbMovimento> Movimentos,
    [property: JsonPropertyName("TRANSFERENCIAS")] IReadOnlyList<TbTransferencia> Transferencias);
