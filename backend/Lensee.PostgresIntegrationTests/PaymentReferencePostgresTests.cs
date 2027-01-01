using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.SharedKernel.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Lensee.PostgresIntegrationTests;

public sealed class PaymentReferencePostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("lensee_payref")
        .WithUsername("lensee_user")
        .WithPassword("SomeStrongPassword123!")
        .Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private PaymentsDbContext CreateContext() => new(
        new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .Options);

    private async Task MigratePrerequisitesAsync()
    {
        var cs = _postgres.GetConnectionString();
        TContext Create<TContext>(Func<DbContextOptions<TContext>, TContext> factory) where TContext : DbContext
            => factory(new DbContextOptionsBuilder<TContext>().UseNpgsql(cs).Options);

        await using var shared = Create<SharedDbContext>(o => new SharedDbContext(o));
        await using var identity = Create<IdentityDbContext>(o => new IdentityDbContext(o));
        await using var catalog = Create<CatalogDbContext>(o => new CatalogDbContext(o));
        await using var inventory = Create<InventoryDbContext>(o => new InventoryDbContext(o));
        await using var crm = Create<CrmDbContext>(o => new CrmDbContext(o));
        await using var finance = Create<FinanceDbContext>(o => new FinanceDbContext(o));
        await using var operations = Create<OperationsDbContext>(o => new OperationsDbContext(o));
        foreach (var db in new[] { shared.Database, identity.Database, catalog.Database, inventory.Database, crm.Database, finance.Database, operations.Database })
        {
            await db.MigrateAsync();
        }
    }

    [PostgreSqlIntegrationFact]
    public async Task Migration_BackfillsDeterministically_RetainsLegacyAndBase32Aliases_EnforcesImmutability_AndPreservesClosureAuditRollbackBarrier()
    {
        var pay1Id = Guid.Parse("11111111-2222-3333-4444-555555555501");
        var pay2Id = Guid.Parse("22222222-3333-4444-5555-666666666602");
        var op1Id = Guid.NewGuid();
        var op2Id = Guid.NewGuid();
        var merchantId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var colId = Guid.Parse("2fff1904-aaaa-bbbb-cccc-1234567890ab");
        var subId = Guid.Parse("33333333-4444-5555-6666-777777777703");
        var cashId = Guid.Parse("44444444-5555-6666-7777-888888888804");
        var refId = Guid.Parse("55555555-6666-7777-8888-999999999905");
        var adjId = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaa06");
        var actorId = Guid.NewGuid();

        await using (var conn = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var ext = conn.CreateCommand();
            ext.CommandText = "create extension if not exists \"uuid-ossp\";";
            await ext.ExecuteNonQueryAsync();
        }

        // Migrate prerequisite contexts first (matching production dependency order),
        // then migrate Payments to the exact migration immediately before 20261220160000_AddCanonicalPaymentReferences
        await MigratePrerequisitesAsync();
        await using (var db = CreateContext())
        {
            var migrator = db.Database.GetService<IMigrator>();
            await migrator.MigrateAsync("20261014233000_AddPaymentOpenQueueReadIndex");
        }

        // Seed pre-migration records directly via SQL (pay2 created earlier than pay1 to verify chronological ordering if applicable)
        await using (var conn = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var seed = conn.CreateCommand();
            seed.CommandText = $"""
                INSERT INTO payments.merchant_receivable_accounts ("Id", merchant_id, status, next_sequence, opened_at, updated_at, opened_by)
                VALUES ('{accountId}', '{merchantId}', 'Open', 1, '2026-01-01 09:00:00', '2026-01-01 09:00:00', '{actorId}');

                INSERT INTO payments.main_payment_logs (id, operation_id, merchant_id, scope, total_amount, amount_paid, pending_amount, payment_method, status, initialized_by, initialized_at, last_modified_at, is_deleted)
                VALUES
                  ('{pay1Id}', '{op1Id}', '{merchantId}', 'MerchantAccount', 1000, 0, 0, 'BankTransfer', 'PendingAdmin', '{actorId}', '2026-02-01 10:00:00', '2026-02-01 10:00:00', false),
                  ('{pay2Id}', '{op2Id}', NULL, 'OtherPayments', 500, 0, 0, 'CashHandToHand', 'PendingAccountant', '{actorId}', '2026-01-15 10:00:00', '2026-01-15 10:00:00', false);

                INSERT INTO payments.merchant_account_collection_drafts ("Id", account_id, scope, amount, payment_method, transaction_reference, status, drafted_by, drafted_at)
                VALUES ('{colId}', '{accountId}', 'MerchantAccount', 250, 'BankTransfer', 'EXT-COL-1', 'PendingAdminReview', '{actorId}', '2026-02-02 10:00:00');

                INSERT INTO payments.installment_sub_logs (id, main_log_id, amount, payment_method, transaction_reference, date_received, sub_log_status, drafted_by, drafted_at)
                VALUES ('{subId}', '{pay1Id}', 100, 'Wallet', 'EXT-SUB-1', '2026-02-03', 'PendingAdminReview', '{actorId}', '2026-02-03 10:00:00');

                INSERT INTO payments.cash_records (id, operation_id, merchant_id, payment_type, sub_type, transaction_reference, amount, status, payment_date, created_by)
                VALUES
                  ('{cashId}', '{op2Id}', NULL, 'CashReceived', 'CashHandToHand', 'CASH-00000000000000000000000000000001', 150, 'PendingAccountant', '2026-02-04 10:00:00', '{actorId}'),
                  ('{refId}', '{op1Id}', '{merchantId}', 'CashRefund', 'BankTransfer', 'EXT-REF-1', 50, 'Completed', '2026-02-05 10:00:00', '{actorId}');

                INSERT INTO payments.financial_adjustments (id, merchant_id, operation_id, adjustment_type, amount, status, created_by, created_at)
                VALUES ('{adjId}', '{merchantId}', '{op1Id}', 'AdditionalCharge', 75, 'PendingApproval', '{actorId}', '2026-02-06 10:00:00');
                """;
            await seed.ExecuteNonQueryAsync();
        }

        // Apply latest migration(s) — must pass inline reconciliation block
        await using (var db = CreateContext())
        {
            await db.Database.MigrateAsync();

            var pay1 = await db.MainPaymentLogs.SingleAsync(v => v.Id == pay1Id);
            var pay2 = await db.MainPaymentLogs.SingleAsync(v => v.Id == pay2Id);
            var col = await db.MerchantAccountCollectionDrafts.SingleAsync(v => v.Id == colId);
            var sub = await db.InstallmentSubLogs.SingleAsync(v => v.Id == subId);
            var cash = await db.CashRecords.SingleAsync(v => v.Id == cashId);
            var refund = await db.CashRecords.SingleAsync(v => v.Id == refId);
            var adj = await db.FinancialAdjustments.SingleAsync(v => v.Id == adjId);

            Assert.Equal("PAY-000000000001", pay2.Reference);
            Assert.Equal("PAY-000000000002", pay1.Reference);
            Assert.Equal("COL-000000000001", col.Reference);
            Assert.Equal("SUB-000000000001", sub.Reference);
            Assert.Equal("CASH-000000000001", cash.Reference);
            Assert.Equal("REF-000000000001", refund.Reference);
            Assert.Equal("ADJ-000000000001", adj.Reference);

            // Preserve relationships and amounts
            Assert.Equal(op1Id, pay1.OperationId);
            Assert.Equal(1000m, pay1.TotalAmount);
            Assert.Equal("EXT-COL-1", col.TransactionReference);

            // Resolve via canonical (case-insensitive) and legacy hex & Base32 aliases
            var colByOld8 = await PaymentReferenceService.ResolveRecordAsync(db, "COL-2FFF1904", CancellationToken.None);
            Assert.NotNull(colByOld8);
            Assert.Equal(col.Reference, colByOld8!.Reference);
            Assert.Equal("COL-2FFF1904", colByOld8.MatchedAlias);

            var colByOld12 = await PaymentReferenceService.ResolveRecordAsync(db, $"COL-{colId:N}"[..16], CancellationToken.None);
            Assert.Equal(col.Reference, colByOld12?.Reference);

            var base32Pay1 = DocumentRecordCodes.Create("PAY", pay1Id);
            var byBase32Pay1 = await PaymentReferenceService.ResolveRecordAsync(db, base32Pay1, CancellationToken.None);
            Assert.NotNull(byBase32Pay1);
            Assert.Equal(pay1.Reference, byBase32Pay1!.Reference);

            var base32CashPay2 = DocumentRecordCodes.Create("CASH", pay2Id);
            var byBase32CashPay2 = await PaymentReferenceService.ResolveRecordAsync(db, base32CashPay2, CancellationToken.None);
            Assert.NotNull(byBase32CashPay2);
            Assert.Equal(pay2.Reference, byBase32CashPay2!.Reference);

            var byRefOld8 = await PaymentReferenceService.ResolveRecordAsync(db, $"REF-{refId:N}"[..12], CancellationToken.None);
            Assert.Equal(refund.Reference, byRefOld8?.Reference);

            // Shorthand lookup without leading zeros resolves canonical code with MatchedAlias == null
            var byColShort = await PaymentReferenceService.ResolveRecordAsync(db, "col-1", CancellationToken.None);
            Assert.NotNull(byColShort);
            Assert.Equal("COL-000000000001", byColShort!.Reference);
            Assert.Null(byColShort.MatchedAlias);

            var byPaySpaceShort = await PaymentReferenceService.ResolveRecordAsync(db, "PAY 2", CancellationToken.None);
            Assert.NotNull(byPaySpaceShort);
            Assert.Equal("PAY-000000000002", byPaySpaceShort!.Reference);
            Assert.Null(byPaySpaceShort.MatchedAlias);

            Assert.Null(await PaymentReferenceService.ResolveRecordAsync(db, "COL-0", CancellationToken.None));

            // 8-digit numeric legacy alias takes precedence over zero-padded shorthand expansion
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO payments.payment_reference_aliases (alias, code) VALUES ('COL-50000000', 'COL-000000000001') ON CONFLICT DO NOTHING;");
            var byNumericAlias = await PaymentReferenceService.ResolveRecordAsync(db, "COL-50000000", CancellationToken.None);
            Assert.NotNull(byNumericAlias);
            Assert.Equal("COL-000000000001", byNumericAlias!.Reference);
            Assert.Equal("COL-50000000", byNumericAlias.MatchedAlias);
        }

        // Immutability enforcement across all 5 tables + payment_references + cash_records.payment_type
        await using (var conn = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            foreach (var sql in new[]
            {
                $"UPDATE payments.main_payment_logs SET reference = 'PAY-999999999999' WHERE id = '{pay1Id}'",
                $"UPDATE payments.merchant_account_collection_drafts SET reference = 'COL-999999999999' WHERE \"Id\" = '{colId}'",
                $"UPDATE payments.installment_sub_logs SET reference = 'SUB-999999999999' WHERE id = '{subId}'",
                $"UPDATE payments.cash_records SET reference = 'CASH-999999999999' WHERE id = '{cashId}'",
                $"UPDATE payments.financial_adjustments SET reference = 'ADJ-999999999999' WHERE id = '{adjId}'",
                $"UPDATE payments.cash_records SET payment_type = 'CashRefund' WHERE id = '{cashId}'",
                $"UPDATE payments.payment_references SET code = 'PAY-888888888888' WHERE record_id = '{pay1Id}'"
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            }
        }

        // Closure cancellation audit rows are durable evidence. Verify rollback is blocked
        // before execution, leaving the latest schema and reference data untouched.
        await using (var db = CreateContext())
        {
            var migrator = db.Database.GetService<IMigrator>();
            Assert.Throws<NotSupportedException>(() => migrator.GenerateScript("20261224120000_AddClosureCancellationAudit", "0"));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
    }

    [PostgreSqlIntegrationFact]
    public async Task ConcurrentInserts_AllocateUniqueSequentialReferencesPerType()
    {
        await using (var conn = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var ext = conn.CreateCommand();
            ext.CommandText = "create extension if not exists \"uuid-ossp\";";
            await ext.ExecuteNonQueryAsync();
        }
        await MigratePrerequisitesAsync();
        await using (var db = CreateContext())
        {
            await db.Database.MigrateAsync();
        }

        var merchantId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO payments.merchant_receivable_accounts ("Id", merchant_id, status, next_sequence, opened_at, updated_at, opened_by)
                VALUES ('{accountId}', '{merchantId}', 'Open', 1, now(), now(), '{actorId}');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        const int count = 25;
        var tasks = Enumerable.Range(0, count).Select(async _ =>
        {
            await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO payments.merchant_account_collection_drafts ("Id", account_id, scope, amount, payment_method, status, drafted_by, drafted_at)
                VALUES (uuid_generate_v4(), @account_id, 'MerchantAccount', 10, 'CashHandToHand', 'Draft', @actor_id, now())
                RETURNING reference;
                """;
            cmd.Parameters.AddWithValue("account_id", accountId);
            cmd.Parameters.AddWithValue("actor_id", actorId);
            return (string)(await cmd.ExecuteScalarAsync())!;
        });

        var refs = await Task.WhenAll(tasks);
        Assert.Equal(count, refs.Distinct(StringComparer.Ordinal).Count());
        var expected = Enumerable.Range(1, count).Select(i => $"COL-{i:D12}").ToHashSet(StringComparer.Ordinal);
        Assert.True(expected.SetEquals(refs));
    }
}
