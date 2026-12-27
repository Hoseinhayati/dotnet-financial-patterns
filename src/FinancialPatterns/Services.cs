using Microsoft.EntityFrameworkCore;

namespace FinancialPatterns;

public sealed class InsufficientFundsException(Guid walletId, Money requested, Money available)
    : InvalidOperationException($"Wallet {walletId} has insufficient funds: requested {requested}, available {available}.");

public sealed class IdempotencyConflictException(string key)
    : InvalidOperationException($"Idempotency key '{key}' was already used with a different payment request.");

public sealed record IdempotentPaymentResult(PaymentRecord Payment, bool IsReplay);

public sealed record ReconciliationMismatch(Guid WalletId, Money CachedBalance, Money LedgerBalance)
{
    public Money Difference => CachedBalance - LedgerBalance;
}

/// <summary>
/// State-based ledger operations: every balance is reconstructable from append-only ledger entries.
/// </summary>
public sealed class LedgerService(FinancialDbContext db)
{
    public async Task<Money> GetDerivedBalanceAsync(Guid walletId, CancellationToken ct = default)
    {
        var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == walletId, ct);
        var sum = await db.LedgerEntries
            .Where(e => e.WalletId == walletId)
            .SumAsync(e => (long?)e.SignedAmountMinor, ct) ?? 0L;

        return new Money(sum, Currency.FromCode(wallet.CurrencyCode));
    }

    public async Task CreditAsync(Guid walletId, Money amount, string reference, CancellationToken ct = default)
    {
        if (amount.Minor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Credit amount must be positive.");
        }

        var wallet = await db.Wallets.SingleAsync(w => w.Id == walletId, ct);
        EnsureMatchingCurrency(wallet, amount);

        db.LedgerEntries.Add(new LedgerEntry
        {
            WalletId = walletId,
            Kind = LedgerEntryKind.Deposit,
            SignedAmountMinor = amount.Minor,
            CurrencyCode = amount.Currency.Code,
            Reference = reference,
            RecordedAt = DateTimeOffset.UtcNow,
        });

        wallet.CachedBalanceMinor = checked(wallet.CachedBalanceMinor + amount.Minor);
        wallet.Version++;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Atomic conditional withdrawal: check and balance decrement happen in one SQL UPDATE statement.
    /// </summary>
    public async Task<bool> TryWithdrawAtomicAsync(Guid walletId, Money amount, string reference, CancellationToken ct = default)
    {
        if (amount.Minor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Withdrawal amount must be positive.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var updated = await db.Wallets
            .Where(w => w.Id == walletId && w.CurrencyCode == amount.Currency.Code && w.CachedBalanceMinor >= amount.Minor)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(w => w.CachedBalanceMinor, w => w.CachedBalanceMinor - amount.Minor)
                    .SetProperty(w => w.Version, w => w.Version + 1),
                ct);

        if (updated != 1)
        {
            return false;
        }

        db.LedgerEntries.Add(new LedgerEntry
        {
            WalletId = walletId,
            Kind = LedgerEntryKind.Withdrawal,
            SignedAmountMinor = -amount.Minor,
            CurrencyCode = amount.Currency.Code,
            Reference = reference,
            RecordedAt = DateTimeOffset.UtcNow,
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Optimistic concurrency withdrawal with bounded retry on concurrent row version changes.
    /// </summary>
    public async Task WithdrawOptimisticAsync(Guid walletId, Money amount, string reference, int maxAttempts = 3, CancellationToken ct = default)
    {
        if (amount.Minor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Withdrawal amount must be positive.");
        }

        for (var attempt = 1; ; attempt++)
        {
            var wallet = await db.Wallets.SingleAsync(w => w.Id == walletId, ct);
            EnsureMatchingCurrency(wallet, amount);

            var available = new Money(wallet.CachedBalanceMinor, Currency.FromCode(wallet.CurrencyCode));
            if (available < amount)
            {
                throw new InsufficientFundsException(walletId, amount, available);
            }

            wallet.CachedBalanceMinor = checked(wallet.CachedBalanceMinor - amount.Minor);
            wallet.Version++;

            db.LedgerEntries.Add(new LedgerEntry
            {
                WalletId = walletId,
                Kind = LedgerEntryKind.Withdrawal,
                SignedAmountMinor = -amount.Minor,
                CurrencyCode = amount.Currency.Code,
                Reference = reference,
                RecordedAt = DateTimeOffset.UtcNow,
            });

            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private static void EnsureMatchingCurrency(WalletAccount wallet, Money amount)
    {
        if (!string.Equals(wallet.CurrencyCode, amount.Currency.Code, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Wallet currency {wallet.CurrencyCode} does not match {amount.Currency.Code}.");
        }
    }
}

/// <summary>
/// Guards payment-gateway callbacks and user retries using a database unique index on IdempotencyKey.
/// </summary>
public sealed class IdempotentPaymentService(FinancialDbContext db)
{
    public async Task<IdempotentPaymentResult> ProcessCreditAsync(
        string idempotencyKey,
        Guid walletId,
        Money amount,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 64)
        {
            throw new ArgumentException("Idempotency key must be 1..64 non-whitespace characters.", nameof(idempotencyKey));
        }

        if (amount.Minor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Payment amount must be positive.");
        }

        var existing = await db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return Replay(existing, walletId, amount);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var payment = new PaymentRecord
        {
            IdempotencyKey = idempotencyKey,
            WalletId = walletId,
            Amount = amount,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Payments.Add(payment);

        var wallet = await db.Wallets.SingleAsync(w => w.Id == walletId, ct);
        wallet.CachedBalanceMinor = checked(wallet.CachedBalanceMinor + amount.Minor);
        wallet.Version++;

        db.LedgerEntries.Add(new LedgerEntry
        {
            WalletId = walletId,
            Kind = LedgerEntryKind.Deposit,
            SignedAmountMinor = amount.Minor,
            CurrencyCode = amount.Currency.Code,
            Reference = idempotencyKey,
            RecordedAt = DateTimeOffset.UtcNow,
        });

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new IdempotentPaymentResult(payment, IsReplay: false);
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();

            var winner = await db.Payments.AsNoTracking()
                .SingleAsync(p => p.IdempotencyKey == idempotencyKey, ct);
            return Replay(winner, walletId, amount);
        }
    }

    private static IdempotentPaymentResult Replay(PaymentRecord original, Guid walletId, Money amount)
    {
        if (original.WalletId != walletId || original.Amount != amount)
        {
            throw new IdempotencyConflictException(original.IdempotencyKey);
        }

        return new IdempotentPaymentResult(original, IsReplay: true);
    }
}

/// <summary>
/// Nightly reconciliation check: compares every wallet's cached balance against its derived ledger sum.
/// </summary>
public sealed class ReconciliationService(FinancialDbContext db)
{
    public async Task<IReadOnlyList<ReconciliationMismatch>> FindMismatchesAsync(CancellationToken ct = default)
    {
        var wallets = await db.Wallets.AsNoTracking().ToListAsync(ct);
        var sums = await db.LedgerEntries
            .GroupBy(e => e.WalletId)
            .Select(g => new { WalletId = g.Key, Total = g.Sum(e => e.SignedAmountMinor) })
            .ToDictionaryAsync(x => x.WalletId, x => x.Total, ct);

        var mismatches = new List<ReconciliationMismatch>();
        foreach (var wallet in wallets)
        {
            var ledgerTotal = sums.GetValueOrDefault(wallet.Id, 0L);
            if (wallet.CachedBalanceMinor != ledgerTotal)
            {
                var currency = Currency.FromCode(wallet.CurrencyCode);
                mismatches.Add(new ReconciliationMismatch(
                    wallet.Id,
                    new Money(wallet.CachedBalanceMinor, currency),
                    new Money(ledgerTotal, currency)));
            }
        }

        return mismatches;
    }
}
