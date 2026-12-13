namespace Lab.Tenancy;

/// <summary>The fully resolved configuration one tenant runs with. A tenant is a banking partner with its own currency, time zone, language and rules.</summary>
public sealed record TenantSettings(
    string Id,
    string Name,
    string Currency,
    string TimeZone,
    string Locale,
    decimal MaxOperation,
    bool KycRequired)
{
    /// <summary>Writes the whole tenant may make per quota window, summed over every caller and every replica. Null takes the service default (TenantQuota:DefaultWriteQuota).</summary>
    public int? WriteQuota { get; init; }

    /// <summary>A disabled tenant keeps its data but may neither read nor write: every service that honors the catalog refuses it.</summary>
    public bool Disabled { get; init; }

    /// <summary>Currencies the tenant may book in. Null means the catalog sets no restriction, so any valid currency is accepted.</summary>
    public IReadOnlyList<string>? AllowedCurrencies { get; init; }

    /// <summary>
    /// The cell the tenant is placed in: the set of stores that hold its data, apart from every other cell. Null means the shared cell.
    /// The catalog gives the starting placement; a migration between cells records the move where every replica reads it.
    /// </summary>
    public string? Cell { get; init; }

    public bool AllowsCurrency(string currency) =>
        AllowedCurrencies is not { Count: > 0 } allowed || allowed.Contains(currency, StringComparer.OrdinalIgnoreCase);
}

/// <summary>One layer of configuration. A null field means "inherit from the layer above".</summary>
public sealed record TenantOverrides
{
    public string? Name { get; init; }
    public string? Currency { get; init; }
    public string? TimeZone { get; init; }
    public string? Locale { get; init; }
    public decimal? MaxOperation { get; init; }
    public bool? KycRequired { get; init; }
    public int? WriteQuota { get; init; }
    public bool? Disabled { get; init; }
    public string[]? AllowedCurrencies { get; init; }
    public string? Cell { get; init; }

    public TenantSettings Apply(TenantSettings baseline) => baseline with
    {
        Name = Name ?? baseline.Name,
        Currency = Currency?.ToUpperInvariant() ?? baseline.Currency,
        TimeZone = TimeZone ?? baseline.TimeZone,
        Locale = Locale ?? baseline.Locale,
        MaxOperation = MaxOperation ?? baseline.MaxOperation,
        KycRequired = KycRequired ?? baseline.KycRequired,
        WriteQuota = WriteQuota ?? baseline.WriteQuota,
        Disabled = Disabled ?? baseline.Disabled,
        AllowedCurrencies = AllowedCurrencies is { Length: > 0 } list ? [.. list.Select(c => c.ToUpperInvariant())] : baseline.AllowedCurrencies,
        Cell = string.IsNullOrWhiteSpace(Cell) ? baseline.Cell : Cell.Trim().ToLowerInvariant(),
    };
}

public sealed class TenantDefinition
{
    public TenantOverrides Settings { get; init; } = new();

    public Dictionary<string, TenantOverrides> Products { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
