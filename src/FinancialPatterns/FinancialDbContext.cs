using Microsoft.EntityFrameworkCore;

namespace FinancialPatterns;

public sealed class WalletAccount
{
    public Guid Id { get; set; }
    public string CurrencyCode { get; set; } = Currency.Irr.Code;

    /// <summary>
    /// Cached projection used for fast balance checks and verified nightly against ledger entries.
    /// </summary>
    public long CachedBalanceMinor { get; set; }

    /// <summary>
    /// Optimistic concurrency version incremented on every balance mutation.
    /// </summary>
    public long Version { get; set; }
}

public enum LedgerEntryKind
{
    Deposit = 1,
    Withdrawal = 2,
    TransferIn = 3,
    TransferOut = 4,
}

public sealed class LedgerEntry
{
    public long Id { get; set; }
    public Guid WalletId { get; set; }
    public LedgerEntryKind Kind { get; set; }

    /// <summary>Signed amount in minor units: positive for credits, negative for debits.</summary>
    public long SignedAmountMinor { get; set; }

    public string CurrencyCode { get; set; } = Currency.Irr.Code;
    public required string Reference { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class PaymentRecord
{
    public long Id { get; set; }
    public required string IdempotencyKey { get; set; }
    public Guid WalletId { get; set; }
    public Money Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class FinancialDbContext(DbContextOptions<FinancialDbContext> options) : DbContext(options)
{
    public DbSet<WalletAccount> Wallets => Set<WalletAccount>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<PaymentRecord> Payments => Set<PaymentRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WalletAccount>(entity =>
        {
            entity.HasKey(w => w.Id);
            entity.Property(w => w.CurrencyCode).HasMaxLength(3).IsRequired();
            entity.Property(w => w.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<LedgerEntry>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.WalletId);
            entity.Property(e => e.CurrencyCode).HasMaxLength(3).IsRequired();
            entity.Property(e => e.Reference).HasMaxLength(64).IsRequired();
        });

        modelBuilder.Entity<PaymentRecord>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.HasIndex(p => p.IdempotencyKey).IsUnique();
            entity.Property(p => p.IdempotencyKey).HasMaxLength(64).IsRequired();
            entity.ComplexProperty(p => p.Amount, money =>
            {
                money.Property(m => m.Minor).HasColumnName("AmountMinor");
                money.Property(m => m.Currency).HasColumnName("AmountCurrency").HasMaxLength(3)
                    .HasConversion(c => c.Code, code => Currency.FromCode(code));
            });
        });
    }
}
