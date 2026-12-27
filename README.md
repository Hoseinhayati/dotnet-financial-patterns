# dotnet-financial-patterns

Focused, testable **.NET 10 / C# 14** building blocks for financial and wallet backends — extracted from the production patterns and articles on [hoseinhayati.ir](https://hoseinhayati.ir/en).

> This repository demonstrates **state-based ledger** correctness patterns with EF Core 10 and SQLite in-memory integration tests. It is a clean reference library, not a drop-in payment processor.

## Patterns included

| Pattern | File | Why it matters |
| --- | --- | --- |
| **Money Value Object** | `src/FinancialPatterns/Money.cs` | Stores integer minor units (`long`), rejects mismatched currencies at the domain boundary, refuses silent precision loss, and splits via `Allocate()` without losing a single unit. |
| **Append-Only Ledger & Derived Balances** | `src/FinancialPatterns/Services.cs` | Every balance is reconstructable from recorded ledger entries instead of trusting a cached column alone. |
| **Idempotency Keys** | `src/FinancialPatterns/Services.cs` | Unique database index on `IdempotencyKey` stops duplicate gateway callbacks and client retries from creating duplicate money, and throws on key reuse with a mismatched payload. |
| **Concurrency Control** | `src/FinancialPatterns/Services.cs` | Demonstrates both atomic conditional updates (`ExecuteUpdateAsync`) and optimistic concurrency tokens with bounded retry. |
| **Reconciliation Check** | `src/FinancialPatterns/Services.cs` | Compares cached wallet projections against derived ledger sums and surfaces exact per-wallet mismatches. |

## Run locally

```bash
dotnet build
dotnet test
```

## Related write-ups

- [Money as a value object in C#](https://hoseinhayati.ir/en/blog/money-value-object-csharp)
- [Idempotency keys for payment APIs in ASP.NET Core](https://hoseinhayati.ir/en/blog/idempotency-keys-payment-api)
- [Optimistic vs pessimistic concurrency in EF Core](https://hoseinhayati.ir/en/blog/ef-core-concurrency-wallet-balance)

## License

MIT — see [LICENSE](LICENSE).
