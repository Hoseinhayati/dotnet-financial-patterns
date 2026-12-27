namespace FinancialPatterns;

/// <summary>
/// Supported currency metadata with integer minor-unit precision.
/// </summary>
public sealed record Currency(string Code, int MinorUnits)
{
    public static readonly Currency Irr = new("IRR", 0);
    public static readonly Currency Usd = new("USD", 2);

    public static Currency FromCode(string code) => code.Trim().ToUpperInvariant() switch
    {
        "IRR" => Irr,
        "USD" => Usd,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown currency."),
    };
}

/// <summary>
/// Represents an amount in a currency's smallest integer unit (Rials, cents).
/// Arithmetic and comparisons across mismatched currencies fail loudly at the domain boundary.
/// </summary>
public readonly record struct Money(long Minor, Currency Currency) : IComparable<Money>
{
    public static Money Zero(Currency currency) => new(0, currency);

    public static Money Rials(long rials) => new(rials, Currency.Irr);

    /// <summary>1 Toman = 10 Rials. Users think in Toman; ledgers store Rials.</summary>
    public static Money Toman(long toman) => new(checked(toman * 10), Currency.Irr);

    public static Money Of(decimal amount, Currency currency)
    {
        var factor = (decimal)Math.Pow(10, currency.MinorUnits);
        var scaled = amount * factor;
        if (scaled != decimal.Truncate(scaled))
        {
            throw new ArgumentException($"{amount} has more precision than {currency.Code} allows.", nameof(amount));
        }

        return new Money(checked((long)scaled), currency);
    }

    public bool IsNegative => Minor < 0;

    public bool IsZero => Minor == 0;

    public static Money operator +(Money a, Money b) => new(checked(a.Minor + b.Minor), SameCurrency(a, b));

    public static Money operator -(Money a, Money b) => new(checked(a.Minor - b.Minor), SameCurrency(a, b));

    public static Money operator -(Money a) => new(checked(-a.Minor), a.Currency);

    public static bool operator <(Money a, Money b) => a.CompareTo(b) < 0;

    public static bool operator >(Money a, Money b) => a.CompareTo(b) > 0;

    public static bool operator <=(Money a, Money b) => a.CompareTo(b) <= 0;

    public static bool operator >=(Money a, Money b) => a.CompareTo(b) >= 0;

    public int CompareTo(Money other)
    {
        SameCurrency(this, other);
        return Minor.CompareTo(other.Minor);
    }

    /// <summary>
    /// Splits an amount by integer ratios without losing or inventing a single minor unit.
    /// Remainders are distributed deterministically to the first parts.
    /// </summary>
    public IReadOnlyList<Money> Allocate(params int[] ratios)
    {
        if (ratios.Length == 0 || ratios.Any(r => r < 0) || ratios.Sum() == 0)
        {
            throw new ArgumentException("Ratios must be non-negative and have a positive sum.", nameof(ratios));
        }

        long minor = Minor;
        long total = ratios.Sum();
        var parts = ratios.Select(r => checked(minor * r) / total).ToArray();
        var remainder = minor - parts.Sum();
        var step = remainder >= 0 ? 1L : -1L;

        for (var i = 0; remainder != 0; i = (i + 1) % parts.Length, remainder -= step)
        {
            parts[i] += step;
        }

        var currency = Currency;
        return [.. parts.Select(p => new Money(p, currency))];
    }

    public override string ToString() => Currency == Currency.Irr
        ? $"{Minor:N0} IRR"
        : $"{Minor / (decimal)Math.Pow(10, Currency.MinorUnits):N2} {Currency.Code}";

    private static Currency SameCurrency(Money a, Money b) =>
        a.Currency == b.Currency
            ? a.Currency
            : throw new InvalidOperationException($"Cannot combine {a.Currency.Code} with {b.Currency.Code}.");
}
