using System.Globalization;

namespace Lab.LegacyMonolith;

public enum LegacyOutcome
{
    Created,
    Replayed,
    InvalidRequest,
    AccountMissing,
    InsufficientFunds,
    KeyReused,
}

public sealed record LegacyTransferResult(LegacyOutcome Outcome, RetornoTransferencia? Retorno);

/// <summary>
/// The monolith's single shared store: accounts, movements and transfers live in three tables that every feature reads and writes,
/// which is exactly what makes the seams hard to find. Every row carries the tenant (CD_EMPRESA) and every read filters by it.
/// </summary>
public sealed class LegacyDatabase(TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly List<TbConta> _contas = [];
    private readonly List<TbMovimento> _movimentos = [];
    private readonly List<TbTransferencia> _transferencias = [];
    private long _seq;
    private long _transferSeq;

    public void OpenAccount(string empresa, string publicId, string holder)
    {
        lock (_gate)
        {
            var nr = LegacyFormats.AccountNumber(publicId);
            if (!_contas.Exists(c => c.CdEmpresa == empresa && c.NrConta == nr))
            {
                _contas.Add(new TbConta(empresa, nr, holder.ToUpperInvariant()));
            }
        }
    }

    public void Deposit(string empresa, string publicId, long cents, string description)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cents);
        lock (_gate)
        {
            var nr = LegacyFormats.AccountNumber(publicId);
            if (!_contas.Exists(c => c.CdEmpresa == empresa && c.NrConta == nr))
            {
                throw new InvalidOperationException("Account does not exist.");
            }

            _movimentos.Add(new TbMovimento(++_seq, empresa, nr, LegacyFormats.Timestamp(clock.GetUtcNow()), "C", LegacyFormats.Amount(cents), description, null));
        }
    }

    public bool HasAccount(string empresa, string nrConta)
    {
        lock (_gate)
        {
            return _contas.Exists(c => c.CdEmpresa == empresa && c.NrConta == nrConta);
        }
    }

    public IReadOnlyList<TbMovimento> Movements(string empresa, string nrConta)
    {
        lock (_gate)
        {
            return _movimentos.Where(m => m.CdEmpresa == empresa && m.NrConta == nrConta).OrderBy(m => m.NrSeq).ToList();
        }
    }

    public IReadOnlyList<TbTransferencia> Transfers(string empresa, string nrConta)
    {
        lock (_gate)
        {
            return _transferencias.Where(t => t.CdEmpresa == empresa && (t.NrContaOrig == nrConta || t.NrContaDest == nrConta)).ToList();
        }
    }

    public Exportacao Export(string empresa)
    {
        lock (_gate)
        {
            return new Exportacao(
                _contas.Where(c => c.CdEmpresa == empresa).ToList(),
                _movimentos.Where(m => m.CdEmpresa == empresa).OrderBy(m => m.NrSeq).ToList(),
                _transferencias.Where(t => t.CdEmpresa == empresa).ToList());
        }
    }

    public LegacyTransferResult Transfer(PedidoTransferencia pedido)
    {
        if (string.IsNullOrWhiteSpace(pedido.CdEmpresa) || string.IsNullOrWhiteSpace(pedido.NrContaOrig) || string.IsNullOrWhiteSpace(pedido.NrContaDest)
            || string.IsNullOrWhiteSpace(pedido.ChIdemp) || pedido.Vl is null || pedido.NrContaOrig == pedido.NrContaDest)
        {
            return new LegacyTransferResult(LegacyOutcome.InvalidRequest, null);
        }

        long cents;
        try
        {
            cents = LegacyFormats.ParseAmount(pedido.Vl);
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return new LegacyTransferResult(LegacyOutcome.InvalidRequest, null);
        }

        if (cents <= 0)
        {
            return new LegacyTransferResult(LegacyOutcome.InvalidRequest, null);
        }

        var empresa = pedido.CdEmpresa;
        var historico = string.IsNullOrWhiteSpace(pedido.DsHistorico) ? "TRANSFERENCIA" : pedido.DsHistorico.Trim();
        lock (_gate)
        {
            var existing = _transferencias.Find(t => t.CdEmpresa == empresa && t.ChIdemp == pedido.ChIdemp);
            if (existing is not null)
            {
                var same = existing.NrContaOrig == pedido.NrContaOrig && existing.NrContaDest == pedido.NrContaDest && existing.Vl == LegacyFormats.Amount(cents);
                return same
                    ? new LegacyTransferResult(LegacyOutcome.Replayed, new RetornoTransferencia(existing, _movimentos.Where(m => m.IdTransf == existing.IdTransf).OrderBy(m => m.NrSeq).ToList()))
                    : new LegacyTransferResult(LegacyOutcome.KeyReused, null);
            }

            if (!_contas.Exists(c => c.CdEmpresa == empresa && c.NrConta == pedido.NrContaOrig)
                || !_contas.Exists(c => c.CdEmpresa == empresa && c.NrConta == pedido.NrContaDest))
            {
                return new LegacyTransferResult(LegacyOutcome.AccountMissing, null);
            }

            if (BalanceLocked(empresa, pedido.NrContaOrig) < cents)
            {
                return new LegacyTransferResult(LegacyOutcome.InsufficientFunds, null);
            }

            var id = string.Create(CultureInfo.InvariantCulture, $"TR{++_transferSeq:D8}");
            var when = LegacyFormats.Timestamp(clock.GetUtcNow());
            var valor = LegacyFormats.Amount(cents);
            var transfer = new TbTransferencia(id, empresa, pedido.NrContaOrig, pedido.NrContaDest, valor, when, pedido.ChIdemp);
            var debit = new TbMovimento(++_seq, empresa, pedido.NrContaOrig, when, "D", valor, historico, id);
            var credit = new TbMovimento(++_seq, empresa, pedido.NrContaDest, when, "C", valor, historico, id);
            _transferencias.Add(transfer);
            _movimentos.Add(debit);
            _movimentos.Add(credit);
            return new LegacyTransferResult(LegacyOutcome.Created, new RetornoTransferencia(transfer, [debit, credit]));
        }
    }

    public static long Balance(IEnumerable<TbMovimento> movimentos) =>
        movimentos.Sum(m => m.TpMov == "D" ? -LegacyFormats.ParseAmount(m.VlMov) : LegacyFormats.ParseAmount(m.VlMov));

    private long BalanceLocked(string empresa, string nrConta) =>
        Balance(_movimentos.Where(m => m.CdEmpresa == empresa && m.NrConta == nrConta));
}
