using FinancialPatterns;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FinancialPatterns.Tests;

public sealed class MoneyTests
{
    [Fact]
    public void Toman_converts_to_ten_rials()
    {
        var money = Money.Toman(250_000);
        Assert.Equal(2_500_000L, money.Minor);
        Assert.Equal(Currency.Irr, money.Currency);
    }

    [Fact]
    public void Adding_different_currencies_throws_at_domain_boundary()
    {
        var rials = Money.Rials(100_000);
        var dollars = Money.Of(10.50m, Currency.Usd);

        Assert.Throws<InvalidOperationException>(() => _ = rials + dollars);
        Assert.Throws<InvalidOperationException>(() => _ = rials.CompareTo(dollars));
    }

    [Fact]
    public void Creating_money_with_excess_precision_throws()
    {
        Assert.Throws<ArgumentException>(() => Money.Of(10.5m, Currency.Irr));
        Assert.Throws<ArgumentException>(() => Money.Of(10.123m, Currency.Usd));
    }

    [Fact]
    public void Allocate_distributes_remainder_without_losing_a_single_rial()
    {
        var parts = Money.Rials(100).Allocate(1, 1, 1);

        Assert.Equal([Money.Rials(34), Money.Rials(33), Money.Rials(33)], parts);
        Assert.Equal(100L, parts.Sum(p => p.Minor));
    }
}

public sealed class FinancialPatternsIntegrationTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<FinancialDbContext> _options;

    public FinancialPatternsIntegrationTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<FinancialDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var db = CreateDb();
        db.Database.EnsureCreated();
    }

    private FinancialDbContext CreateDb() => new(_options);

    [Fact]
    public async Task Derived_balance_matches_append_only_ledger_and_reconciliation_passes()
    {
        var walletId = Guid.NewGuid();
        await using (var db = CreateDb())
        {
            db.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR" });
            await db.SaveChangesAsync();

            var ledger = new LedgerService(db);
            await ledger.CreditAsync(walletId, Money.Toman(50_000), "dep-1");
            var withdrew = await ledger.TryWithdrawAtomicAsync(walletId, Money.Toman(12_500), "wd-1");

            Assert.True(withdrew);
            Assert.Equal(Money.Toman(37_500), await ledger.GetDerivedBalanceAsync(walletId));

            var mismatches = await new ReconciliationService(db).FindMismatchesAsync();
            Assert.Empty(mismatches);
        }
    }

    [Fact]
    public async Task Reconciliation_catches_a_50000_rial_cached_balance_mismatch()
    {
        var walletId = Guid.NewGuid();
        await using var db = CreateDb();
        db.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR" });
        await db.SaveChangesAsync();

        var ledger = new LedgerService(db);
        await ledger.CreditAsync(walletId, Money.Rials(1_000_000), "dep-1");

        // Simulate a corrupted cached column that drifted by 50,000 Rials from the ledger.
        await db.Wallets
            .Where(w => w.Id == walletId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.CachedBalanceMinor, 950_000L));

        var mismatches = await new ReconciliationService(db).FindMismatchesAsync();

        var mismatch = Assert.Single(mismatches);
        Assert.Equal(walletId, mismatch.WalletId);
        Assert.Equal(Money.Rials(950_000), mismatch.CachedBalance);
        Assert.Equal(Money.Rials(1_000_000), mismatch.LedgerBalance);
        Assert.Equal(Money.Rials(-50_000), mismatch.Difference);
    }

    [Fact]
    public async Task Idempotent_payment_replays_duplicate_callback_without_double_credit()
    {
        var walletId = Guid.NewGuid();
        await using var db = CreateDb();
        db.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR" });
        await db.SaveChangesAsync();

        var service = new IdempotentPaymentService(db);
        var first = await service.ProcessCreditAsync("gw-ref-98765", walletId, Money.Rials(500_000));
        var second = await service.ProcessCreditAsync("gw-ref-98765", walletId, Money.Rials(500_000));

        Assert.False(first.IsReplay);
        Assert.True(second.IsReplay);
        Assert.Equal(first.Payment.Id, second.Payment.Id);

        var balance = await new LedgerService(db).GetDerivedBalanceAsync(walletId);
        Assert.Equal(Money.Rials(500_000), balance);
    }

    [Fact]
    public async Task Reusing_idempotency_key_with_different_amount_throws_conflict()
    {
        var walletId = Guid.NewGuid();
        await using var db = CreateDb();
        db.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR" });
        await db.SaveChangesAsync();

        var service = new IdempotentPaymentService(db);
        await service.ProcessCreditAsync("gw-ref-conflict", walletId, Money.Rials(500_000));

        await Assert.ThrowsAsync<IdempotencyConflictException>(
            () => service.ProcessCreditAsync("gw-ref-conflict", walletId, Money.Rials(900_000)));
    }

    [Fact]
    public async Task Atomic_withdrawal_refuses_overdraft_and_preserves_exact_balance()
    {
        var walletId = Guid.NewGuid();
        await using var db = CreateDb();
        db.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR" });
        await db.SaveChangesAsync();

        var ledger = new LedgerService(db);
        await ledger.CreditAsync(walletId, Money.Rials(100), "seed");

        Assert.True(await ledger.TryWithdrawAtomicAsync(walletId, Money.Rials(80), "wd-1"));
        Assert.False(await ledger.TryWithdrawAtomicAsync(walletId, Money.Rials(80), "wd-2"));
        Assert.Equal(Money.Rials(20), await ledger.GetDerivedBalanceAsync(walletId));
    }

    [Fact]
    public async Task Optimistic_concurrency_detects_stale_version_and_succeeds_after_retry()
    {
        var walletId = Guid.NewGuid();
        await using (var seed = CreateDb())
        {
            seed.Wallets.Add(new WalletAccount { Id = walletId, CurrencyCode = "IRR", CachedBalanceMinor = 1_000, Version = 1 });
            seed.LedgerEntries.Add(new LedgerEntry
            {
                WalletId = walletId,
                Kind = LedgerEntryKind.Deposit,
                SignedAmountMinor = 1_000,
                CurrencyCode = "IRR",
                Reference = "seed",
                RecordedAt = DateTimeOffset.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        // Load wallet in context A, mutate version in context B before A saves.
        await using var ctxA = CreateDb();
        await using var ctxB = CreateDb();
        var staleWallet = await ctxA.Wallets.SingleAsync(w => w.Id == walletId);

        await new LedgerService(ctxB).WithdrawOptimisticAsync(walletId, Money.Rials(300), "wd-b");

        staleWallet.CachedBalanceMinor -= 200;
        staleWallet.Version++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxA.SaveChangesAsync());

        // Fresh retry succeeds against updated balance (700 -> 500).
        ctxA.ChangeTracker.Clear();
        await new LedgerService(ctxA).WithdrawOptimisticAsync(walletId, Money.Rials(200), "wd-a");

        await using var verify = CreateDb();
        Assert.Equal(Money.Rials(500), await new LedgerService(verify).GetDerivedBalanceAsync(walletId));
        Assert.Empty(await new ReconciliationService(verify).FindMismatchesAsync());
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
