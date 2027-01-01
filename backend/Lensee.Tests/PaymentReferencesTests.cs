using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lensee.Host.Infrastructure;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.SharedKernel.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lensee.Tests;

public sealed class PaymentReferencesTests : IClassFixture<ReportsEndpointFactory>
{
    private readonly ReportsEndpointFactory _factory;

    public PaymentReferencesTests(ReportsEndpointFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task AllFivePaymentTables_AssignCanonical12DigitReferences_AndEnforceImmutability()
    {
        using var scope = _factory.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

        var merchantId = Guid.NewGuid();
        var account = new MerchantReceivableAccount
        {
            Id = Guid.NewGuid(),
            MerchantId = merchantId,
            Status = "Open",
            NextSequence = 1,
            OpenedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            OpenedBy = Guid.NewGuid()
        };
        payments.MerchantReceivableAccounts.Add(account);

        var log = new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            OperationId = Guid.NewGuid(),
            MerchantId = merchantId,
            Scope = "MerchantAccount",
            TotalAmount = 500m,
            AmountPaid = 0m,
            PaymentMethod = "BankTransfer",
            Status = "PendingAdmin",
            InitializedBy = Guid.NewGuid(),
            InitializedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow
        };
        var sub = new InstallmentSubLog
        {
            Id = Guid.NewGuid(),
            MainLogId = log.Id,
            Amount = 200m,
            PaymentMethod = "BankTransfer",
            TransactionReference = "BNK-SUB-7788",
            DateReceived = new DateOnly(2026, 12, 20),
            SubLogStatus = "PendingAdminReview",
            DraftedBy = Guid.NewGuid(),
            DraftedAt = DateTime.UtcNow
        };
        var col = new MerchantAccountCollectionDraft
        {
            Id = Guid.NewGuid(),
            AccountId = account.Id,
            Scope = "MerchantAccount",
            Amount = 300m,
            PaymentMethod = "Wallet",
            TransactionReference = "WLT-COL-9911",
            Status = "PendingAdminReview",
            DraftedBy = Guid.NewGuid(),
            DraftedAt = DateTime.UtcNow
        };
        var cashReceipt = new CashRecord
        {
            Id = Guid.NewGuid(),
            OperationId = log.OperationId,
            PaymentType = "CashReceived",
            SubType = "CashHandToHand",
            TransactionReference = $"CASH-{Guid.NewGuid():N}",
            Amount = 100m,
            Status = "PendingAccountant",
            PaymentDate = DateTime.UtcNow,
            CreatedBy = Guid.NewGuid()
        };
        var refund = new CashRecord
        {
            Id = Guid.NewGuid(),
            OperationId = log.OperationId,
            MerchantId = merchantId,
            PaymentType = "CashRefund",
            SubType = "BankTransfer",
            TransactionReference = "BNK-REF-3322",
            Amount = 50m,
            Status = "Completed",
            PaymentDate = DateTime.UtcNow,
            CreatedBy = Guid.NewGuid()
        };
        var adjustment = new FinancialAdjustment
        {
            Id = Guid.NewGuid(),
            MerchantId = merchantId,
            OperationId = log.OperationId,
            AdjustmentType = "AdditionalCharge",
            Amount = 75m,
            Status = "PendingApproval",
            LineageKind = "SourceLinked",
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        };

        payments.MainPaymentLogs.Add(log);
        payments.InstallmentSubLogs.Add(sub);
        payments.MerchantAccountCollectionDrafts.Add(col);
        payments.CashRecords.AddRange(cashReceipt, refund);
        payments.FinancialAdjustments.Add(adjustment);
        await payments.SaveChangesAsync();

        Assert.Matches("^PAY-[0-9]{12}$", log.Reference);
        Assert.Matches("^SUB-[0-9]{12}$", sub.Reference);
        Assert.Matches("^COL-[0-9]{12}$", col.Reference);
        Assert.Matches("^CASH-[0-9]{12}$", cashReceipt.Reference);
        Assert.Matches("^REF-[0-9]{12}$", refund.Reference);
        Assert.Matches("^ADJ-[0-9]{12}$", adjustment.Reference);

        Assert.Null(PaymentReferenceService.FormatExternalTransactionReference(cashReceipt.SubType, cashReceipt.TransactionReference));
        Assert.Equal("BNK-REF-3322", PaymentReferenceService.FormatExternalTransactionReference(refund.SubType, refund.TransactionReference));

        log.Reference = "PAY-999999999999";
        await Assert.ThrowsAsync<InvalidOperationException>(() => payments.SaveChangesAsync());
    }

    [Fact]
    public async Task ReferenceLookup_ResolvesCanonicalAndLegacyAliases_AndReceiptEndpointsRenderSupportedRecordTypes()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();

        string payRef;
        string colRef;
        Guid colId;
        string subRef;
        Guid subId;
        string cashRef;
        Guid cashId;
        string refCode;
        Guid refId;
        string adjRef;
        Guid adjId;
        string voucherRef;
        Guid voucherId;

        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var log = await payments.MainPaymentLogs.SingleAsync(v => v.Id == seed.PaymentId);
            payRef = log.Reference;

            var account = await payments.MerchantReceivableAccounts.SingleAsync(v => v.MerchantId == seed.MerchantId);
            var col = new MerchantAccountCollectionDraft
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                SourceOperationId = seed.OperationId,
                Scope = "MerchantAccount",
                Amount = 420m,
                PaymentMethod = "BankTransfer",
                TransactionReference = "EXT-COL-420",
                Status = "PendingAdminReview",
                DraftedBy = Guid.NewGuid(),
                DraftedAt = DateTime.UtcNow
            };
            var sub = new InstallmentSubLog
            {
                Id = Guid.NewGuid(),
                MainLogId = seed.PaymentId,
                Amount = 150m,
                PaymentMethod = "Wallet",
                TransactionReference = "EXT-SUB-150",
                DateReceived = new DateOnly(2026, 8, 10),
                SubLogStatus = "PendingAdminReview",
                DraftedBy = Guid.NewGuid(),
                DraftedAt = DateTime.UtcNow
            };
            var cash = new CashRecord
            {
                Id = Guid.NewGuid(),
                OperationId = seed.OperationId,
                PaymentType = "CashReceived",
                SubType = "CashHandToHand",
                TransactionReference = $"CASH-{Guid.NewGuid():N}",
                Amount = 80m,
                Status = "PendingAccountant",
                PaymentDate = DateTime.UtcNow,
                CreatedBy = Guid.NewGuid()
            };
            var refund = new CashRecord
            {
                Id = Guid.NewGuid(),
                OperationId = seed.OperationId,
                MerchantId = seed.MerchantId,
                PaymentType = "CashRefund",
                SubType = "BankTransfer",
                TransactionReference = "EXT-REF-050",
                Amount = 50m,
                Status = "Completed",
                PaymentDate = DateTime.UtcNow,
                CreatedBy = Guid.NewGuid()
            };
            var adj = new FinancialAdjustment
            {
                Id = Guid.NewGuid(),
                MerchantId = seed.MerchantId,
                OperationId = seed.OperationId,
                AdjustmentType = "CashRefund",
                RefundPaymentMethod = "BankTransfer",
                RefundTransactionReference = "EXT-ADJ-060",
                Amount = 60m,
                Status = "Approved",
                LineageKind = "SourceLinked",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            };
            var voucher = new FinancialAdjustment
            {
                Id = Guid.NewGuid(),
                MerchantId = seed.MerchantId,
                OperationId = seed.OperationId,
                AdjustmentType = "BalanceReduction",
                Amount = 35m,
                Status = "Approved",
                LineageKind = "SourceLinked",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            };

            payments.MerchantAccountCollectionDrafts.Add(col);
            payments.InstallmentSubLogs.Add(sub);
            payments.CashRecords.AddRange(cash, refund);
            payments.FinancialAdjustments.AddRange(adj, voucher);
            await payments.SaveChangesAsync();

            colId = col.Id; colRef = col.Reference;
            subId = sub.Id; subRef = sub.Reference;
            cashId = cash.Id; cashRef = cash.Reference;
            refId = refund.Id; refCode = refund.Reference;
            adjId = adj.Id; adjRef = adj.Reference;
            voucherId = voucher.Id; voucherRef = voucher.Reference;
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.PaymentsRead, LenseePermissions.ReportsRead);

        // Case-insensitive canonical lookup
        var byCanonical = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{colRef.ToLowerInvariant()}");
        Assert.Equal(colRef, byCanonical.GetProperty("reference").GetString());
        Assert.Equal("COL", byCanonical.GetProperty("kind").GetString());
        Assert.Equal("EXT-COL-420", byCanonical.GetProperty("transactionReference").GetString());
        Assert.Equal("OP-2026-000001", byCanonical.GetProperty("operationNumber").GetString());

        // Legacy hex alias lookup (COL-8 and COL-12)
        var colHex8 = $"COL-{colId:N}"[..12].ToUpperInvariant();
        var colHex12 = $"COL-{colId:N}"[..16].ToUpperInvariant();
        var byCol8 = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{colHex8}");
        Assert.Equal(colRef, byCol8.GetProperty("reference").GetString());
        Assert.Equal(colHex8, byCol8.GetProperty("matchedAlias").GetString());

        var byCol12 = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{colHex12}");
        Assert.Equal(colRef, byCol12.GetProperty("reference").GetString());

        // Legacy Base32 DocumentRecordCodes lookup for MainPaymentLog
        var base32Pay = DocumentRecordCodes.Create("PAY", seed.PaymentId);
        var byBase32 = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{base32Pay}");
        Assert.Equal(payRef, byBase32.GetProperty("reference").GetString());
        Assert.Equal(base32Pay, byBase32.GetProperty("matchedAlias").GetString());

        // Cash synthetic CASH-{32-hex} token must be hidden as external reference
        var byCash = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{cashRef}");
        Assert.Equal(JsonValueKind.Null, byCash.GetProperty("transactionReference").ValueKind);

        // Payment history must include canonical references & separate external transaction references
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/history?pageSize=50&search={Uri.EscapeDataString(subRef)}");
        var historyItems = history.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(historyItems, item => item.GetProperty("reference").GetString() == subRef
            && item.GetProperty("transactionReference").GetString() == "EXT-SUB-150");

        // All payment receipt branches, including non-refund financial adjustments,
        // render valid PDFs in EN and AR.
        foreach (var (recordId, expectedRef, expectedFilePrefix) in new[]
        {
            (seed.PaymentId, payRef, "PaymentReceipt"),
            (colId, colRef, "PaymentReceipt"),
            (subId, subRef, "PaymentReceipt"),
            (cashId, cashRef, "CashReceipt"),
            (refId, refCode, "RefundReceipt"),
            (adjId, adjRef, "RefundReceipt"),
            (voucherId, voucherRef, "AdjustmentVoucher")
        })
        {
            foreach (var language in new[] { "en", "ar" })
            {
                using var response = await client.GetAsync($"/api/v1/reports/payments/{recordId}/receipt.pdf?language={language}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var fileName = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName;
                Assert.StartsWith($"{expectedFilePrefix}_{expectedRef}_", fileName, StringComparison.Ordinal);
                Assert.EndsWith(".pdf", fileName, StringComparison.OrdinalIgnoreCase);
                var bytes = await response.Content.ReadAsByteArrayAsync();
                Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
                Assert.True(bytes.Length > 1_000, $"Document PDF for {expectedRef} ({language}) was unexpectedly small.");
            }
        }
    }

    [Fact]
    public async Task ShorthandReferences_NormalizeWithoutLeadingZeros_PreserveLegacyAliasPrecedence_AndLinkMerchantColAllocations()
    {
        // Unit assertions on TryNormalizeShorthandReference
        Assert.True(PaymentReferenceService.TryNormalizeShorthandReference("COL-1", out var norm1));
        Assert.Equal("COL-000000000001", norm1);
        Assert.True(PaymentReferenceService.TryNormalizeShorthandReference("  col 25 ", out var norm2));
        Assert.Equal("COL-000000000025", norm2);
        Assert.True(PaymentReferenceService.TryNormalizeShorthandReference("pay007", out var norm3));
        Assert.Equal("PAY-000000000007", norm3);
        Assert.True(PaymentReferenceService.TryNormalizeShorthandReference("ADJ-000000000012", out var norm4));
        Assert.Equal("ADJ-000000000012", norm4);

        Assert.False(PaymentReferenceService.TryNormalizeShorthandReference("COL-0", out _));
        Assert.False(PaymentReferenceService.TryNormalizeShorthandReference("COL-000000000000", out _));
        Assert.False(PaymentReferenceService.TryNormalizeShorthandReference("COL-1000000000000", out _));
        Assert.False(PaymentReferenceService.TryNormalizeShorthandReference("OP-1", out _));

        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();

        string payRef;
        string numericAliasColRef;
        string multiAllocColRef;
        string singleAllocColRef;
        Guid op2Id;

        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var log = await payments.MainPaymentLogs.SingleAsync(v => v.Id == seed.PaymentId);
            payRef = log.Reference;

            var op1 = await operations.OperationLogs.SingleAsync(v => v.Id == seed.OperationId);
            op2Id = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = op2Id,
                OperationNumber = "OP-2026-000002",
                OperationType = "WholesaleSale",
                Status = "Completed",
                SourceLocationId = op1.SourceLocationId,
                ClientId = seed.MerchantId,
                ClientName = op1.ClientName,
                PaymentMethod = "MerchantAccount",
                CreatedBy = op1.CreatedBy,
                ConfirmedBy = op1.ConfirmedBy,
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();

            var account = await payments.MerchantReceivableAccounts.SingleAsync(v => v.MerchantId == seed.MerchantId);
            var ob1 = new MerchantOperationObligation
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                OperationId = seed.OperationId,
                OriginalAmount = 500m,
                PostedAt = DateTime.UtcNow,
                Status = "Open",
                SourceType = "Operation",
                SourceId = seed.OperationId
            };
            var ob2 = new MerchantOperationObligation
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                OperationId = op2Id,
                OriginalAmount = 300m,
                PostedAt = DateTime.UtcNow,
                Status = "Open",
                SourceType = "Operation",
                SourceId = op2Id
            };
            payments.MerchantOperationObligations.AddRange(ob1, ob2);

            // Draft whose first 8 hex digits are purely decimal digits (50000000) to verify legacy alias precedence
            var numericHexCol = new MerchantAccountCollectionDraft
            {
                Id = Guid.Parse("50000000-1111-2222-3333-444444444444"),
                AccountId = account.Id,
                Scope = "MerchantAccount",
                Amount = 100m,
                PaymentMethod = "BankTransfer",
                TransactionReference = "EXT-LEGACY-HEX8",
                Status = "PendingAdminReview",
                DraftedBy = Guid.NewGuid(),
                DraftedAt = DateTime.UtcNow
            };

            // Merchant-level COL (SourceOperationId == null) allocated across TWO operations
            var multiColId = Guid.NewGuid();
            var multiAllocCol = new MerchantAccountCollectionDraft
            {
                Id = multiColId,
                AccountId = account.Id,
                SourceOperationId = null,
                Scope = "MerchantAccount",
                Amount = 600m,
                PaymentMethod = "BankTransfer",
                TransactionReference = "EXT-MULTI-COL",
                AllocationsJson = JsonSerializer.Serialize(new[]
                {
                    new MerchantAllocationInput(ob1.Id, 400m),
                    new MerchantAllocationInput(ob2.Id, 200m)
                }),
                Status = "Confirmed",
                DraftedBy = Guid.NewGuid(),
                DraftedAt = DateTime.UtcNow
            };
            var multiEntry = new MerchantAccountEntry
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                Sequence = 99,
                EntryType = "Collection",
                DebitAmount = 0m,
                CreditAmount = 600m,
                PaymentMethod = "BankTransfer",
                TransactionReference = "EXT-MULTI-COL",
                SourceType = "PaymentCollection",
                SourceId = multiColId,
                Status = "Posted",
                PostedBy = Guid.NewGuid(),
                PostedAt = DateTime.UtcNow
            };
            payments.MerchantEntryAllocations.AddRange(
                new MerchantEntryAllocation { Id = Guid.NewGuid(), EntryId = multiEntry.Id, ObligationId = ob1.Id, Amount = 400m, AllocatedAt = DateTime.UtcNow },
                new MerchantEntryAllocation { Id = Guid.NewGuid(), EntryId = multiEntry.Id, ObligationId = ob2.Id, Amount = 200m, AllocatedAt = DateTime.UtcNow });

            // Merchant-level COL (SourceOperationId == null) with pending AllocationsJson to a SINGLE operation
            var singleAllocCol = new MerchantAccountCollectionDraft
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                SourceOperationId = null,
                Scope = "MerchantAccount",
                Amount = 150m,
                PaymentMethod = "Wallet",
                TransactionReference = "EXT-SINGLE-COL",
                AllocationsJson = JsonSerializer.Serialize(new[] { new MerchantAllocationInput(ob2.Id, 150m) }),
                Status = "PendingAdminReview",
                DraftedBy = Guid.NewGuid(),
                DraftedAt = DateTime.UtcNow
            };

            payments.MerchantAccountEntries.Add(multiEntry);
            payments.MerchantAccountCollectionDrafts.AddRange(numericHexCol, multiAllocCol, singleAllocCol);
            await payments.SaveChangesAsync();

            numericAliasColRef = numericHexCol.Reference;
            multiAllocColRef = multiAllocCol.Reference;
            singleAllocColRef = singleAllocCol.Reference;
        }

        static string ShorthandOf(string canonical, string sep = "-")
        {
            var parts = canonical.Split('-', 2);
            return $"{parts[0]}{sep}{long.Parse(parts[1])}";
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(
            LenseeRoles.Admin,
            LenseePermissions.PaymentsRead,
            LenseePermissions.OperationsRead,
            LenseePermissions.ReportsRead);

        // Shorthand lookups (with hyphen, space, lowercase, no separator) resolve canonical code with matchedAlias == null
        var payShort = ShorthandOf(payRef).ToLowerInvariant();
        var byPayShort = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{Uri.EscapeDataString(payShort)}");
        Assert.Equal(payRef, byPayShort.GetProperty("reference").GetString());
        Assert.Equal(JsonValueKind.Null, byPayShort.GetProperty("matchedAlias").ValueKind);

        var colSpaceShort = ShorthandOf(multiAllocColRef, " ");
        var byColSpace = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{Uri.EscapeDataString(colSpaceShort)}");
        Assert.Equal(multiAllocColRef, byColSpace.GetProperty("reference").GetString());
        Assert.Equal(JsonValueKind.Null, byColSpace.GetProperty("matchedAlias").ValueKind);
        // Multi-invoice merchant COL stays merchant-level (no single operationNumber chosen)
        Assert.Equal(JsonValueKind.Null, byColSpace.GetProperty("operationNumber").ValueKind);

        var colNoSepShort = ShorthandOf(singleAllocColRef, "");
        var byColSingle = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/references/{Uri.EscapeDataString(colNoSepShort)}");
        Assert.Equal(singleAllocColRef, byColSingle.GetProperty("reference").GetString());
        Assert.Equal("OP-2026-000002", byColSingle.GetProperty("operationNumber").GetString());

        // COL-0 is rejected as 404
        using (var zeroResp = await client.GetAsync("/api/v1/payments/references/COL-0"))
        {
            Assert.Equal(HttpStatusCode.NotFound, zeroResp.StatusCode);
        }

        // 8-digit numeric legacy hex alias COL-50000000 takes precedence over zero-padding to COL-000050000000
        var byLegacyNumericHex = await client.GetFromJsonAsync<JsonElement>("/api/v1/payments/references/COL-50000000");
        Assert.Equal(numericAliasColRef, byLegacyNumericHex.GetProperty("reference").GetString());
        Assert.Equal("COL-50000000", byLegacyNumericHex.GetProperty("matchedAlias").GetString());

        // Single-operation picker resolves single-allocated merchant COL by shorthand, but refuses multi-allocated COL
        var resolvedSingleOp = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/operations/resolve?reference={Uri.EscapeDataString(ShorthandOf(singleAllocColRef))}");
        Assert.Equal(op2Id, resolvedSingleOp.GetProperty("operationId").GetGuid());
        using (var multiOpResp = await client.GetAsync($"/api/v1/payments/operations/resolve?reference={Uri.EscapeDataString(ShorthandOf(multiAllocColRef))}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, multiOpResp.StatusCode);
        }

        // GetLinkedOperationIdsAsync & Payments/Reports search by shorthand merchant COL returns ALL allocated merchant operations
        using (var verifyScope = _factory.Services.CreateScope())
        {
            var payments = verifyScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var resolvedMultiCol = await PaymentReferenceService.ResolveRecordAsync(payments, ShorthandOf(multiAllocColRef), CancellationToken.None);
            Assert.NotNull(resolvedMultiCol);
            var linkedOpIds = await PaymentReferenceService.GetLinkedOperationIdsAsync(payments, resolvedMultiCol!, CancellationToken.None);
            Assert.Contains(seed.OperationId, linkedOpIds);
            Assert.Contains(op2Id, linkedOpIds);
        }

        var reportResult = await client.GetFromJsonAsync<JsonElement>($"/api/v1/reports/payments?pageSize=20&search={Uri.EscapeDataString(ShorthandOf(multiAllocColRef))}");
        var reportOpNumbers = reportResult.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("operationNumber").GetString())
            .ToArray();
        Assert.Contains("OP-2026-000001", reportOpNumbers);
    }
}
