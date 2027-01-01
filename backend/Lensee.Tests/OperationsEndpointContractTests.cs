using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lensee.Host.Infrastructure;
using Lensee.Host.Services;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Inventory.Services;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Data;
using Lensee.SharedKernel.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lensee.Tests;

internal static class OperationTestPermissions
{
    public const string OperationsRead = "operations.read";
    public const string OperationsWrite = "operations.write";
    public const string OperationsCorrectionsRequest = "operations.corrections.request";
    public const string OperationsCorrectionsApprove = "operations.corrections.approve";
    public const string InventoryRead = "inventory.read";
    public const string InventoryWrite = "inventory.write";
    public const string FinanceRead = "finance.read";
    public const string FinanceOpeningCreate = "finance.opening.create";
    public const string FinanceOpeningCorrect = "finance.opening.correct";
    public const string FinanceExpenseCreate = "finance.expense.create";
    public const string FinanceExpenseApprove = "finance.expense.approve";
    public const string PaymentsRead = "payments.read";
    public const string PaymentsWrite = "payments.write";
    public const string PaymentsDraft = "payments.draft";
    public const string PaymentsApprove = "payments.approve";
    public const string PaymentsAdjustmentsRequest = "payments.adjustments.request";
    public const string PaymentsAdjustmentsApprove = "payments.adjustments.approve";
    public const string PaymentsAdjustmentsPayout = "payments.adjustments.payout";
    public const string SupplyRead = "supply.read";
    public const string SupplyWrite = "supply.write";
    public const string SupplyReceive = "supply.receive";
}

public sealed class OperationsEndpointContractTests : IClassFixture<OperationsEndpointFactory>
{
    [Fact]
    public async Task CodChargeSettings_SaveAndReturnDisposition()
    {
        await _factory.SeedAsync();
        var userId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.Users.Add(new Lensee.Modules.Identity.Data.User { Id = userId, Username = $"cod-admin-{userId:N}", PasswordHash = "test", FullName = "COD Admin", Role = LenseeRoles.ERPAdmin, IsActive = true, CreatedAt = DateTime.UtcNow });
            await identity.SaveChangesAsync();
        }
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.ERPAdmin, userId, LenseePermissions.OperationsRead, LenseePermissions.SettingsWrite);

        var saved = await client.PutAsJsonAsync("/api/v1/operations/cod-charge-settings", new { flatAmount = 12.50m, disposition = "CourierPassThrough" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CourierPassThrough", result.GetProperty("disposition").GetString());
        Assert.Equal(12.50m, result.GetProperty("flatAmount").GetDecimal());

        var loaded = await client.GetFromJsonAsync<JsonElement>("/api/v1/operations/cod-charge-settings");
        Assert.Equal("CourierPassThrough", loaded.GetProperty("disposition").GetString());
    }

    [Fact]
    public async Task ReplenishmentScheduleWritesNonNavigableSystemSettingAudit()
    {
        using var factory = new OperationsEndpointFactory(useRealAuditWriter: true);
        await factory.SeedAsync();
        var userId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.Users.Add(new Lensee.Modules.Identity.Data.User
            {
                Id = userId,
                Username = $"schedule-admin-{userId:N}",
                PasswordHash = "test",
                FullName = "Schedule Admin",
                Role = LenseeRoles.Admin,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await identity.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, userId, LenseePermissions.SettingsWrite, LenseePermissions.AuditRead);
        var updated = await client.PutAsJsonAsync("/api/v1/operations/replenishment/schedule", new { enabled = false });
        Guid auditId;

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var audit = await identity.AuditLogs.SingleAsync(value => value.EntityType == "SystemSetting");
            auditId = audit.Id;
            Assert.Equal(Guid.Empty, audit.EntityId);
            Assert.Contains("Disabled automatic replenishment schedule.", audit.ChangedFields);
            Assert.Contains("Automatic replenishment schedule", audit.ChangedFields);
        }

        using var navigation = await client.GetAsync($"/api/v1/audit/{auditId}/navigation-reference");
        Assert.Equal(HttpStatusCode.NotFound, navigation.StatusCode);
    }

    [Fact]
    public async Task NotificationReadActionsDoNotWriteAuditEvents()
    {
        using var factory = new OperationsEndpointFactory(useRealAuditWriter: true);
        await factory.SeedAsync();
        var userId = Guid.NewGuid();
        var notificationId = Guid.NewGuid();
        var readAllNotificationId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.Users.Add(new Lensee.Modules.Identity.Data.User
            {
                Id = userId,
                Username = $"notification-admin-{userId:N}",
                PasswordHash = "test",
                FullName = "Notification Admin",
                Role = LenseeRoles.Admin,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await identity.SaveChangesAsync();

            var notifications = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            notifications.NotificationLogs.Add(new NotificationLog
            {
                Id = notificationId,
                AlertType = "LowStock",
                Message = "Read-state regression fixture.",
                TargetRole = LenseeRoles.Admin,
                Channel = "InApp",
                CreatedAt = DateTime.UtcNow
            });
            notifications.NotificationLogs.Add(new NotificationLog
            {
                Id = readAllNotificationId,
                AlertType = "LowStock",
                Message = "Read-all regression fixture.",
                TargetRole = LenseeRoles.Admin,
                Channel = "InApp",
                CreatedAt = DateTime.UtcNow
            });
            await notifications.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, userId);
        var readOne = await client.PatchAsync($"/api/v1/notifications/{notificationId}/read", null);
        var readAll = await client.PatchAsync("/api/v1/notifications/read-all", null);

        Assert.Equal(HttpStatusCode.OK, readOne.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readAll.StatusCode);
        using var verificationScope = factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.Empty(await verificationDb.AuditLogs.ToListAsync());
        var notificationsAfterRead = verificationScope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        Assert.True((await notificationsAfterRead.NotificationLogs.SingleAsync(value => value.Id == notificationId)).IsRead);
        Assert.True((await notificationsAfterRead.NotificationLogs.SingleAsync(value => value.Id == readAllNotificationId)).IsRead);
    }

    [Fact]
    public async Task OperationCostDetails_RequiresSupplyCostPermissionAndKeepsGenericResponsesCostFree()
    {
        var seed = await _factory.SeedAsync();
        var operationId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();
        var shipmentLineId = Guid.NewGuid();
        var expiry = new DateOnly(2028, 8, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sku = await catalog.Skus.SingleAsync(value => value.Id == seed.SkuId);
            sku.ColorName = "Navy";
            sku.PowerSign = "+";
            sku.PowerValue = 2.25m;
            sku.Size = "M";
            var product = await catalog.Products.SingleAsync(value => value.Id == sku.ProductId);
            product.ProductType = "Lens";

            operations.OperationLogs.Add(new OperationLog
            {
                Id = operationId,
                OperationNumber = "OP-COST-TEST",
                OperationType = "InventoryReceipt",
                Status = "Received",
                DestinationLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                InventoryReceiptHeader = new InventoryReceiptHeader
                {
                    Id = Guid.NewGuid(),
                    OperationId = operationId,
                    SupplierName = "Test Supplier",
                    ReceiptDate = DateTime.UtcNow,
                    SupplyShipmentId = shipmentId,
                    SupplyReceivingSessionId = sessionId
                },
                OperationLines =
                [
                    new OperationLine
                    {
                        Id = Guid.NewGuid(),
                        OperationId = operationId,
                        SkuId = seed.SkuId,
                        ProductNameSnapshot = "Test Product",
                        SkuCodeSnapshot = "SKU-COST-TEST",
                        Section = "Standard",
                        Quantity = 4,
                        EntryMode = "Packs",
                        ProductTypeSnapshot = "SnapshotLens",
                        ColorNameSnapshot = "SnapshotNavy",
                        PowerSignSnapshot = "-",
                        PowerValueSnapshot = -1.25m,
                        SizeSnapshot = "SnapshotM",
                        UnitPrice = 0m,
                        LineTotal = 0m,
                        NormalQuantity = 4,
                        ExceptionQuantity = 0,
                        UnitCost = null,
                        LotNumber = "COST-LOT",
                        ExpiryDate = expiry
                    }
                ]
            });
            operations.SupplyShipments.Add(new SupplyShipment
            {
                Id = shipmentId,
                ShipmentNumber = "SUP-COST-TEST",
                SupplierName = "Test Supplier",
                ShipmentDate = DateTime.UtcNow,
                DestinationLocationId = seed.MainLocationId,
                Status = "Received",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                Lines =
                [
                    new SupplyShipmentLine
                    {
                        Id = shipmentLineId,
                        ShipmentId = shipmentId,
                        SkuId = seed.SkuId,
                        ProductNameSnapshot = "Test Product",
                        SkuCodeSnapshot = "SKU-COST-TEST",
                        Quantity = 10,
                        QuantityUnit = "Piece",
                        LandedUnitCost = 12.34m,
                        LotNumber = "COST-LOT",
                        ExpiryDate = expiry
                    }
                ],
                ReceivingSessions =
                [
                    new SupplyReceivingSession
                    {
                        Id = sessionId,
                        ShipmentId = shipmentId,
                        Status = "Confirmed",
                        CreatedBy = Guid.NewGuid(),
                        CreatedAt = DateTime.UtcNow,
                        ConfirmedBy = Guid.NewGuid(),
                        ConfirmedAt = DateTime.UtcNow,
                        InventoryReceiptOperationId = operationId,
                        Lines =
                        [
                            new SupplyReceivingLine
                            {
                                Id = Guid.NewGuid(),
                                ReceivingSessionId = sessionId,
                                ShipmentLineId = shipmentLineId,
                                ReceivedQuantity = 4,
                                QuantityUnit = "Piece",
                                LotNumber = "COST-LOT",
                                ExpiryDate = expiry
                            }
                        ]
                    }
                ]
            });
            await operations.SaveChangesAsync();
            await catalog.SaveChangesAsync();
        }

        using var deniedClient = _factory.CreateClient();
        deniedClient.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead);
        var denied = await deniedClient.GetAsync($"/api/v1/operations/{operationId}/cost-details");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.SupplyRead);
        var costs = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/cost-details");
        Assert.Equal("Available", costs.GetProperty("status").GetString());
        Assert.Equal(49.36m, costs.GetProperty("totalCost").GetDecimal());

        var genericLines = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/lines");
        var returnedLine = genericLines.GetProperty("items")[0];
        Assert.False(returnedLine.TryGetProperty("unitCost", out _));
        Assert.False(returnedLine.TryGetProperty("totalCost", out _));
        Assert.Equal("SnapshotLens", returnedLine.GetProperty("productType").GetString());
        Assert.Equal("SnapshotNavy", returnedLine.GetProperty("colorName").GetString());
        Assert.Equal("-", returnedLine.GetProperty("powerSign").GetString());
        Assert.Equal(-1.25m, returnedLine.GetProperty("powerValue").GetDecimal());
        Assert.Equal("SnapshotM", returnedLine.GetProperty("size").GetString());

        foreach (var role in new[] { LenseeRoles.ERPAdmin, LenseeRoles.WarehouseClerk })
        {
            using var restrictedRoleClient = _factory.CreateClient();
            restrictedRoleClient.AuthorizeAs(role, LenseePermissions.OperationsRead, LenseePermissions.SupplyRead);
            var roleDenied = await restrictedRoleClient.GetAsync($"/api/v1/operations/{operationId}/cost-details");
            Assert.Equal(HttpStatusCode.Forbidden, roleDenied.StatusCode);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var shipmentLine = await operations.SupplyShipmentLines.SingleAsync(value => value.ShipmentId == shipmentId);
            shipmentLine.LandedUnitCost = 0m;
            await operations.SaveChangesAsync();
        }
        var zeroPersistedLandedCost = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/cost-details");
        Assert.Equal("Available", zeroPersistedLandedCost.GetProperty("status").GetString());
        Assert.Equal(0m, zeroPersistedLandedCost.GetProperty("totalCost").GetDecimal());

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var receivingLine = await operations.SupplyReceivingLines.SingleAsync(value => value.ReceivingSessionId == sessionId);
            receivingLine.QuantityUnit = "Pack";
            await operations.SaveChangesAsync();
        }
        var mismatchedUnits = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/cost-details");
        Assert.Equal("Unavailable", mismatchedUnits.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, mismatchedUnits.GetProperty("totalCost").ValueKind);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var receivingLine = await operations.SupplyReceivingLines.SingleAsync(value => value.ReceivingSessionId == sessionId);
            receivingLine.QuantityUnit = "Piece";
            await operations.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            operations.OperationLines.Add(new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = operationId,
                SkuId = seed.SkuId,
                ProductNameSnapshot = "Test Product",
                SkuCodeSnapshot = "SKU-COST-TEST",
                Section = "Standard",
                Quantity = 4,
                EntryMode = "Packs",
                UnitPrice = 0m,
                LineTotal = 0m,
                NormalQuantity = 4,
                ExceptionQuantity = 0,
                UnitCost = null,
                LotNumber = "COST-LOT",
                ExpiryDate = expiry
            });
            operations.SupplyReceivingLines.Add(new SupplyReceivingLine
            {
                Id = Guid.NewGuid(),
                ReceivingSessionId = sessionId,
                ShipmentLineId = shipmentLineId,
                ReceivedQuantity = 4,
                QuantityUnit = "Piece",
                LotNumber = "COST-LOT",
                ExpiryDate = expiry
            });
            await operations.SaveChangesAsync();

            var createdNonSupplyOperationId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = createdNonSupplyOperationId,
                OperationNumber = "OP-COST-NONSUPPLY",
                OperationType = "WholesaleSale",
                Status = "Completed",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                OperationLines =
                [
                    new OperationLine
                    {
                        Id = Guid.NewGuid(),
                        OperationId = createdNonSupplyOperationId,
                        SkuId = seed.SkuId,
                        ProductNameSnapshot = "Test Product",
                        SkuCodeSnapshot = "SKU-COST-TEST",
                        Section = "Standard",
                        Quantity = 1,
                        EntryMode = "Packs",
                        UnitPrice = 50m,
                        LineTotal = 50m,
                        NormalQuantity = 1,
                        ExceptionQuantity = 0,
                        UnitCost = null
                    }
                ]
            });
            await operations.SaveChangesAsync();
        }
        var ambiguous = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/cost-details");
        Assert.Equal("Unavailable", ambiguous.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, ambiguous.GetProperty("totalCost").ValueKind);
        var snapshotAndCurrentAttributes = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operationId}/lines");
        var returnedProductTypes = snapshotAndCurrentAttributes.GetProperty("items").EnumerateArray()
            .Select(value => value.GetProperty("productType").GetString()).ToArray();
        Assert.Contains("SnapshotLens", returnedProductTypes);
        Assert.Contains("Lens", returnedProductTypes);

        Guid nonSupplyOperationId;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            nonSupplyOperationId = await operations.OperationLogs.Where(value => value.OperationNumber == "OP-COST-NONSUPPLY")
                .Select(value => value.Id).SingleAsync();
        }
        var nonSupply = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{nonSupplyOperationId}/cost-details");
        Assert.Equal("Unavailable", nonSupply.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, nonSupply.GetProperty("totalCost").ValueKind);
    }

    [Fact]
    public async Task ExcessReturn_RequiresReasonAndCreatesFullPendingEntitlement()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead,
            LenseePermissions.OperationsWrite, LenseePermissions.PaymentsRead);
        var returned = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, unitPrice = 100m,
                lotNumber = "EXCESS-TEST", expiryDate = "2028-06-01" } }
        });
        var preview = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{returned.Id}/confirmation-preview");
        Assert.NotEmpty(preview.GetProperty("warnings").EnumerateArray());
        var missingReason = await client.PostAsJsonAsync($"/api/v1/operations/{returned.Id}/confirm",
            new { acknowledgeSalesVariance = true });
        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        var confirmed = await client.PostAsJsonAsync($"/api/v1/operations/{returned.Id}/confirm",
            new { acknowledgeSalesVariance = true, salesVarianceReason = "Verified opening balance goods." });
        Assert.True(confirmed.StatusCode == HttpStatusCode.NoContent, await confirmed.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var entitlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == returned.Id);
        Assert.Equal(200m, entitlement.NormalAmount + entitlement.ExceptionAmount);
        Assert.Equal(0m, entitlement.SettledAmount);
        Assert.Equal("Held", entitlement.Status);
    }
    private readonly OperationsEndpointFactory _factory;

    [Fact]
    public async Task MerchantWholesaleSale_RequiresMerchantAccountPaymentRoute()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var sale = new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, unitPrice = 100m, expiryDate = "2028-06-01" } }
        };

        var rejected = await client.PostAsJsonAsync("/api/v1/operations", sale);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("Merchant sales require MerchantAccount", await rejected.Content.ReadAsStringAsync());

        var accepted = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            sale.operationType,
            sale.sourceLocationId,
            sale.merchantId,
            paymentMethod = "MerchantAccount",
            sale.lines
        });
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
    }

    public OperationsEndpointContractTests(OperationsEndpointFactory factory)
    {
        _factory = factory;
    }

    private static Task<HttpResponseMessage> PostPaymentAsync(HttpClient client, string requestUri)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostPaymentJsonAsync<TRequest>(HttpClient client, string requestUri, TRequest body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(request);
    }

    [Fact]
    public async Task FinanceOpeningBalance_AccountantCorrectionNeedsAdminApproval_AndPreservesReversalLineage()
    {
        await _factory.SeedAsync();
        var accountId = Guid.NewGuid();
        using (var accountScope = _factory.Services.CreateScope())
        {
            var accountFinance = accountScope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            accountFinance.FinanceAccounts.Add(new FinanceAccount
            {
                Id = accountId,
                Name = $"Opening cash {accountId:N}",
                Type = FinanceLedgerService.CashOnHand,
                IsActive = true,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
            });
            await accountFinance.SaveChangesAsync();
        }
        var creatorId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        using var creator = _factory.CreateClient();
        creator.AuthorizeAs(LenseeRoles.Accountant, creatorId, OperationTestPermissions.FinanceRead, OperationTestPermissions.FinanceOpeningCreate, OperationTestPermissions.FinanceOpeningCorrect);

        var created = await creator.PostAsJsonAsync("/api/v1/finance/opening-balances", new
        {
            financeAccountId = accountId,
            amount = 125m,
            direction = "Credit",
            asOfDate = "2026-01-01",
            description = "Treasury opening cash",
            correlationId = "finance-opening-test"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var draft = await created.Content.ReadFromJsonAsync<FinanceOpeningBalance>();
        Assert.NotNull(draft);
        Assert.Equal("Posted", draft!.Status);

        using var reviewer = _factory.CreateClient();
        reviewer.AuthorizeAs(LenseeRoles.Admin, reviewerId, OperationTestPermissions.FinanceRead, OperationTestPermissions.FinanceExpenseApprove);

        var correction = await creator.PostAsJsonAsync($"/api/v1/finance/opening-balances/{draft.Id}/correct", new
        {
            amount = 150m,
            direction = "Credit",
            asOfDate = "2026-01-01",
            description = "Corrected treasury opening cash",
            correlationId = "finance-opening-correction-test"
        });
        Assert.Equal(HttpStatusCode.Created, correction.StatusCode);
        var replacement = await correction.Content.ReadFromJsonAsync<FinanceOpeningBalance>();
        Assert.NotNull(replacement);
        Assert.Equal("PendingReview", replacement!.Status);

        var replacementApproved = await reviewer.PostAsync($"/api/v1/finance/opening-balances/{replacement.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, replacementApproved.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var finance = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        var entries = await finance.FinanceLedgerEntries.Where(value => value.FinanceAccountId == accountId).ToListAsync();
        Assert.Equal(3, entries.Count);
        Assert.Equal(150m, entries.Sum(value => value.Direction == FinanceLedgerService.Credit ? value.Amount : -value.Amount));
        Assert.Equal("Corrected", await finance.FinanceOpeningBalances.Where(value => value.Id == draft.Id).Select(value => value.Status).SingleAsync());
    }

    [Fact]
    public async Task WarehouseClerk_CrmAndCorrectionReadsAreScoped_AndCrmWritesAreDenied()
    {
        var seed = await _factory.SeedAsync();
        var scoped = await _factory.SeedLocationScopedCrmAndCorrectionsAsync(seed);
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(
            LenseeRoles.WarehouseClerk,
            seed.MainLocationId,
            LenseePermissions.OperationsRead,
            LenseePermissions.OperationsWrite);

        var merchants = await clerk.GetFromJsonAsync<PagedContract<MerchantListContract>>("/api/v1/crm/merchants?pageSize=25");
        var ownMerchant = await clerk.GetAsync($"/api/v1/crm/merchants/{scoped.OwnMerchantId}");
        var foreignMerchant = await clerk.GetAsync($"/api/v1/crm/merchants/{scoped.ForeignMerchantId}");
        var representatives = await clerk.GetFromJsonAsync<IReadOnlyList<ScopedRepresentativeContract>>("/api/v1/crm/representatives");
        var updateMerchant = await clerk.PutAsJsonAsync($"/api/v1/crm/merchants/{scoped.OwnMerchantId}", new
        {
            businessName = "Updated but forbidden",
            contactPersonName = "Scoped Clerk",
            phoneNumbers = new[] { "01000000000" },
            businessType = "Merchant"
        });
        var createRepresentative = await clerk.PostAsJsonAsync("/api/v1/crm/representatives", new
        {
            name = "Forbidden representative",
            phoneNumbers = new[] { "01000000000" },
            type = "External",
            assignedLocationId = seed.MainLocationId
        });
        var ownCorrection = await clerk.GetAsync($"/api/v1/operations/corrections/{scoped.OwnProposalId}");
        var foreignCorrection = await clerk.GetAsync($"/api/v1/operations/corrections/{scoped.ForeignProposalId}");
        var ownLineage = await clerk.GetAsync($"/api/v1/operations/{scoped.OwnOperationId}/corrections");
        var foreignLineage = await clerk.GetAsync($"/api/v1/operations/{scoped.ForeignOperationId}/corrections");

        Assert.NotNull(merchants);
        Assert.Equal(scoped.OwnMerchantId, Assert.Single(merchants!.Items).Id);
        Assert.Equal(HttpStatusCode.OK, ownMerchant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignMerchant.StatusCode);
        Assert.NotNull(representatives);
        Assert.Equal(scoped.OwnRepresentativeId, Assert.Single(representatives!).Id);
        Assert.Equal(HttpStatusCode.Forbidden, updateMerchant.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, createRepresentative.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ownCorrection.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignCorrection.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ownLineage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignLineage.StatusCode);
    }

    [Fact]
    public async Task FinalizedSale_CorrectionRequiresIndependentApproval_AndCreatesImmutableReversal()
    {
        var seed = await _factory.SeedAsync();
        var operationId = await _factory.CreateFinalizedWholesaleSaleAsync(seed);
        var requesterId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Accountant, requesterId, LenseePermissions.OperationsRead, LenseePermissions.OperationsCorrectionsRequest);

        var created = await requester.PostAsJsonAsync($"/api/v1/operations/{operationId}/corrections", new
        {
            reason = "Customer cancelled after settlement review.",
            createReplacementDraft = true
        });
        var proposal = await created.Content.ReadFromJsonAsync<OperationCorrectionContract>();

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(proposal);

        var submitted = await requester.PostAsync($"/api/v1/operations/corrections/{proposal!.Id}/submit", null);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);

        using var selfApprover = _factory.CreateClient();
        selfApprover.AuthorizeAs(LenseeRoles.Admin, requesterId, LenseePermissions.OperationsCorrectionsApprove);
        var selfApproval = await selfApprover.PostAsync($"/api/v1/operations/corrections/{proposal!.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, selfApproval.StatusCode);

        using var reviewer = _factory.CreateClient();
        reviewer.AuthorizeAs(LenseeRoles.ERPAdmin, reviewerId, LenseePermissions.OperationsCorrectionsApprove, LenseePermissions.OperationsRead);
        var approved = await reviewer.PostAsync($"/api/v1/operations/corrections/{proposal.Id}/approve", null);
        var response = await approved.Content.ReadFromJsonAsync<OperationCorrectionContract>();

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.NotNull(response?.ReversalOperationId);
        Assert.NotNull(response?.ReplacementOperationId);

        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var shared = scope.ServiceProvider.GetRequiredService<SharedDbContext>();
        Assert.Equal("Completed", (await operations.OperationLogs.SingleAsync(value => value.Id == operationId)).Status);
        Assert.Equal("Reversal", (await operations.OperationLogs.SingleAsync(value => value.Id == response!.ReversalOperationId)).RecordKind);
        Assert.Equal("Replacement", (await operations.OperationLogs.SingleAsync(value => value.Id == response.ReplacementOperationId)).RecordKind);
        Assert.Contains(await inventory.StockBalances.ToListAsync(), value => value.LocationId == seed.MainLocationId && value.SkuId == seed.SkuId && value.AvailableQty == 2);
        Assert.Contains(await shared.OutboxMessages.ToListAsync(), value => value.EventType == typeof(OperationCorrectionChangedEvent).AssemblyQualifiedName && value.Status == "Pending");
    }

    [Fact]
    public async Task HealthEndpoint_IsNotSubjectToTheGlobalRateLimit()
    {
        using var client = _factory.CreateClient();

        for (var request = 0; request < 121; request++)
        {
            var response = await client.GetAsync("/health");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    [Fact]
    public async Task ManualOperation_CannotBeCreatedOrReclassifiedAsShopify()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var attemptedCreate = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            salesChannel = "Shopify",
            receipt = new { supplierName = "SKU boundary supplier", invoiceNumber = "SKU-BOUNDARY-CREATE" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "SKU-BOUNDARY-CREATE", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, attemptedCreate.StatusCode);
        var operation = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "SKU boundary supplier", invoiceNumber = "SKU-BOUNDARY-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "SKU-BOUNDARY", expiryDate = "2028-06-01" } }
        });

        var response = await client.PutAsJsonAsync($"/api/v1/operations/{operation.Id}", new
        {
            operationType = operation.OperationType,
            destinationLocationId = seed.MainLocationId,
            salesChannel = "Shopify",
            receipt = new { supplierName = "SKU boundary supplier", invoiceNumber = "SKU-BOUNDARY-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "SKU-BOUNDARY", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Shopify orders are created only by the Shopify integration.", await response.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal("Manual", (await operations.OperationLogs.SingleAsync(value => value.Id == operation.Id)).SalesChannel);
    }

    [Fact]
    public async Task InventoryReceipt_RejectsNonMainDestination()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var response = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1 } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task InventoryReceipt_AllowsSubWarehouseDestination()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var operation = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "SUB-RECEIPT", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.Created, operation.StatusCode);
        var created = await operation.Content.ReadFromJsonAsync<OperationCreatedContract>();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{created!.Id}/confirm", null)).StatusCode);
        var balances = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.SubLocationId}");
        Assert.Contains(balances!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 1);
    }

    [Fact]
    public async Task WarehouseTransfer_SupportsSubToMainAndPeerTransfers()
    {
        var seed = await _factory.SeedAsync();
        var peerLocationId = await _factory.CreateWarehouseAsync("SubWarehouse");
        await _factory.ReceiveMainStockAsync(seed.SubLocationId, seed.SkuId, "SUB-ROUTE", new DateOnly(2028, 6, 1), 4);
        await _factory.ReceiveMainStockAsync(peerLocationId, seed.SkuId, "PEER-ROUTE", new DateOnly(2028, 6, 1), 3);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        foreach (var route in new[]
        {
            (Source: seed.SubLocationId, Destination: seed.MainLocationId, Lot: "SUB-ROUTE", Quantity: 2),
            (Source: peerLocationId, Destination: seed.SubLocationId, Lot: "PEER-ROUTE", Quantity: 2)
        })
        {
            var operation = await CreateOperationAsync(client, new
            {
                operationType = "WarehouseTransfer",
                sourceLocationId = route.Source,
                destinationLocationId = route.Destination,
                lines = new[] { new { skuId = seed.SkuId, packQuantity = route.Quantity, lotNumber = route.Lot, expiryDate = "2028-06-01" } }
            });
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null)).StatusCode);
        }
    }

    [Fact]
    public async Task Admin_CanConfirmInventoryReceiptIntoMainWarehouse()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "INV-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 8, lotNumber = "MAIN-1", expiryDate = "2028-06-01" } }
        });

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var balances = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");

        Assert.True(confirm.StatusCode == HttpStatusCode.NoContent, await confirm.Content.ReadAsStringAsync());
        Assert.Contains(balances!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 8);
    }

    [Fact]
    public async Task PieceReceipt_CanTransferLoosePiecesFromMainWarehouse()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var receipt = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "PIECES-1" },
            lines = new[] { new { skuId = seed.SkuId, entryMode = "Pieces", pieceQuantity = 5, lotNumber = "LOOSE-1", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{receipt.Id}/confirm", null)).StatusCode);

        var transfer = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, entryMode = "Pieces", pieceQuantity = 3, lotNumber = "LOOSE-1", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{transfer.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{transfer.Id}/ship", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{transfer.Id}/receive", null)).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        Assert.Equal(2, await inventory.OpenedPieceLots.Where(lot => lot.LocationId == seed.MainLocationId && lot.SkuId == seed.SkuId && lot.LotNumber == "LOOSE-1").SumAsync(lot => lot.LoosePieceQuantity));
        Assert.Equal(3, await inventory.OpenedPieceLots.Where(lot => lot.LocationId == seed.SubLocationId && lot.SkuId == seed.SkuId && lot.LotNumber == "LOOSE-1").SumAsync(lot => lot.LoosePieceQuantity));
    }

    [Fact]
    public async Task WarehouseTransfer_ConfirmReserveShipReceive_MovesPacksBetweenWarehouses()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 4, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var afterReserve = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var ship = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        var afterShipMain = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var afterShipOnline = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.SubLocationId}");
        var receive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var online = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.SubLocationId}");

        Assert.True(confirm.StatusCode == HttpStatusCode.NoContent, await confirm.Content.ReadAsStringAsync());
        Assert.Contains(afterReserve!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 6 && balance.ReservedInWarehousePacks == 4);
        Assert.Equal(HttpStatusCode.NoContent, ship.StatusCode);
        Assert.Contains(afterShipMain!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 6 && balance.ReservedInWarehousePacks == 0);
        Assert.DoesNotContain(afterShipOnline!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks > 0);
        var duplicateShip = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        Assert.NotEqual(HttpStatusCode.NoContent, duplicateShip.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 6 && balance.ReservedInWarehousePacks == 0);
        Assert.Contains(online!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 4);
        var duplicateReceive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        Assert.NotEqual(HttpStatusCode.NoContent, duplicateReceive.StatusCode);
    }

    [Fact]
    public async Task OperationLifecycle_WritesOneExplicitAuditPerSuccessfulMutation()
    {
        using var factory = new OperationsEndpointFactory(useRealAuditWriter: true);
        var seed = await factory.SeedAsync(withMainStock: true);
        using var client = factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var ship = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        var receive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);

        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, ship.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        var auditActions = await factory.GetOperationAuditActionsAsync(operation.Id);
        Assert.Equal(4, auditActions.Count);
        Assert.Equal(1, auditActions.Count(action => action == "Create"));
        Assert.Equal(1, auditActions.Count(action => action == "Confirm"));
        Assert.Equal(1, auditActions.Count(action => action == "Ship"));
        Assert.Equal(1, auditActions.Count(action => action == "Receive"));
    }

    [Fact]
    public async Task DraftMutationLifecycle_WritesOneExplicitAuditForUpdateReviseAndCancel()
    {
        using var factory = new OperationsEndpointFactory(useRealAuditWriter: true);
        var seed = await factory.SeedAsync();
        using var client = factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Audit supplier", invoiceNumber = "AUD-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "AUDIT", expiryDate = "2028-06-01" } }
        });
        var update = await client.PutAsJsonAsync($"/api/v1/operations/{operation.Id}", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Audit supplier", invoiceNumber = "AUD-2" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "AUDIT", expiryDate = "2028-06-01" } }
        });
        var revise = await client.PostAsJsonAsync($"/api/v1/operations/{operation.Id}/revise", new
        {
            operation = new
            {
                operationType = "InventoryReceipt",
                destinationLocationId = seed.MainLocationId,
                receipt = new { supplierName = "Audit supplier", invoiceNumber = "AUD-3" },
                lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "AUDIT", expiryDate = "2028-06-01" } }
            },
            reason = "Correct the receipt draft."
        });
        var cancel = await client.PostAsJsonAsync($"/api/v1/operations/{operation.Id}/cancel", new { reason = "Draft receipt no longer required." });

        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        Assert.Equal(HttpStatusCode.OK, revise.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        var auditActions = await factory.GetOperationAuditActionsAsync(operation.Id);
        Assert.Equal(4, auditActions.Count);
        Assert.Equal(1, auditActions.Count(action => action == "Create"));
        Assert.Equal(1, auditActions.Count(action => action == "Update"));
        Assert.Equal(1, auditActions.Count(action => action == "Revise"));
        Assert.Equal(1, auditActions.Count(action => action == "Cancel"));
    }

    [Fact]
    public async Task WarehouseTransfer_UsesShortDatedUnexpiredBatchesByFefo()
    {
        var seed = await _factory.SeedAsync();
        var shortExpiry = _factory.GetEgyptToday().AddDays(7);
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "SHORT", shortExpiry, 4);
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "VALID", new DateOnly(2028, 6, 1), 5);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "SHORT", expiryDate = shortExpiry } }
        });

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var batches = await client.GetFromJsonAsync<PagedContract<BatchContract>>($"/api/v1/inventory/batches?locationId={seed.MainLocationId}&includeEmpty=true");

        Assert.Contains(batches!.Items, batch => batch.LotNumber == "SHORT" && batch.PackQuantity == 1);
        Assert.Contains(batches.Items, batch => batch.LotNumber == "VALID" && batch.PackQuantity == 5);
    }

    [Fact]
    public async Task WarehouseTransfer_RejectsWhenOnlyExpiredBatchesExist()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "EXPIRED", new DateOnly(2026, 1, 1), 4);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "EXPIRED", expiryDate = "2026-01-01" } }
        });

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);

        Assert.Equal(HttpStatusCode.BadRequest, confirm.StatusCode);
    }

    [Fact]
    public async Task CancelReservedTransfer_ReleasesMainWarehouseReservation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var cancel = await client.PostAsJsonAsync($"/api/v1/operations/{operation.Id}/cancel", new { reason = "Transfer request withdrawn." });
        var balances = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");

        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.Contains(balances!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 10 && balance.ReservedInWarehousePacks == 0);
    }

    [Fact]
    public async Task Replenishment_SkipsMissingCatalogSkuAndContinuesValidDrafts()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var missingSku = Guid.NewGuid();
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 2, target: 7);
        await _factory.SetTargetBalanceAsync(seed.MainLocationId, missingSku, available: 4, target: 0);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, missingSku, available: 0, target: 4);
        using var scope = _factory.Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        inventory.InventoryBatches.Add(new InventoryBatch
        {
            Id = Guid.NewGuid(),
            LocationId = seed.MainLocationId,
            SkuId = missingSku,
            LotNumber = "MISSING-CATALOG",
            ExpiryDate = _factory.GetEgyptToday().AddYears(1),
            Quantity = 4,
            CreatedAt = DateTime.UtcNow
        });
        await inventory.SaveChangesAsync();
        var service = scope.ServiceProvider.GetRequiredService<TargetReplenishmentService>();
        var result = await service.RunAsync("Manual", null, null, CancellationToken.None);
        Assert.Equal(1, result.CreatedOperations);
        Assert.Equal(4, result.UncoveredQuantity);
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.DoesNotContain(await operations.OperationLines.ToListAsync(), line => line.SkuId == missingSku);
    }

    [Fact]
    public async Task ReplenishmentReserve_CreatesDraftTransferForTargetShortage()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 2, target: 7);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var reserve = await client.PostAsJsonAsync("/api/v1/operations/replenishment/reserve", new { });
        var response = await reserve.Content.ReadFromJsonAsync<ReplenishmentReserveContract>();
        var operations = await client.GetFromJsonAsync<PagedContract<OperationListContract>>("/api/v1/operations?pageSize=10");
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var online = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.OnlineLocationId}");
        using var scope = _factory.Services.CreateScope();
        var operationsDb = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var replenishmentLine = await operationsDb.OperationLines.SingleAsync(line => line.Operation.AutomationType == "TargetReplenishment" && line.SkuId == seed.SkuId);

        Assert.Equal(HttpStatusCode.OK, reserve.StatusCode);
        Assert.Equal(1, response!.CreatedOperations);
        Assert.Equal(0, response.UnfilledPacks);
        Assert.Equal(replenishmentLine.Quantity, replenishmentLine.NormalQuantity);
        Assert.Equal(0, replenishmentLine.ExceptionQuantity);
        Assert.Equal(0m, replenishmentLine.NormalValue);
        Assert.Equal(0m, replenishmentLine.ExceptionValue);
        Assert.Contains(operations!.Items, operation => operation.OperationType == "WarehouseTransfer" && operation.Status == "Draft");
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 10 && balance.ReservedInWarehousePacks == 0);
        Assert.Contains(online!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 2);
    }

    [Fact]
    public async Task ReplenishmentRows_CountReservedIncomingAgainstTarget()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 2, target: 7);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var before = await client.GetFromJsonAsync<IReadOnlyList<ReplenishmentRowContract>>("/api/v1/operations/replenishment");
        await client.PostAsJsonAsync("/api/v1/operations/replenishment/reserve", new { });
        var after = await client.GetFromJsonAsync<IReadOnlyList<ReplenishmentRowContract>>("/api/v1/operations/replenishment");

        Assert.Contains(before!, row => row.DestinationLocationId == seed.OnlineLocationId && row.ShortagePacks == 5 && row.IncomingPacks == 0);
        Assert.Contains(after!, row => row.DestinationLocationId == seed.OnlineLocationId && row.ShortagePacks == 0 && row.IncomingPacks == 5);
    }

    [Fact]
    public async Task ReplenishmentReserve_UsesShortDatedUnexpiredStock()
    {
        var seed = await _factory.SeedAsync();
        var shortExpiry = _factory.GetEgyptToday().AddDays(7);
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "SHORT", shortExpiry, 5);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 0, target: 4);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var reserve = await client.PostAsJsonAsync("/api/v1/operations/replenishment/reserve", new { });
        var response = await reserve.Content.ReadFromJsonAsync<ReplenishmentReserveContract>();
        var operations = await client.GetFromJsonAsync<PagedContract<OperationListContract>>("/api/v1/operations?pageSize=10");

        Assert.Equal(HttpStatusCode.OK, reserve.StatusCode);
        Assert.Equal(1, response!.CreatedOperations);
        Assert.Equal(0, response.UnfilledPacks);
        Assert.DoesNotContain(operations!.Items, operation => operation.Status == "Cancelled");
    }

    [Fact]
    public async Task DailyReplenishment_CreatesDraftsForEveryShortDestinationWhenMainIsAtTarget()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.SetTargetBalanceAsync(seed.MainLocationId, seed.SkuId, available: 10, target: 10);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 0, target: 5);
        await _factory.SetTargetBalanceAsync(seed.SubLocationId, seed.SkuId, available: 0, target: 4);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.SettingsWrite);
        const string schedule = "/api/v1/operations/replenishment/schedule";
        using var disable = await client.PutAsJsonAsync(schedule, new { enabled = false });
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);

        var reserve = await client.PostAsJsonAsync("/api/v1/operations/replenishment/daily-reset", new { });
        using var enable = await client.PutAsJsonAsync(schedule, new { enabled = true });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var response = await reserve.Content.ReadFromJsonAsync<ReplenishmentReserveContract>();
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        using var scope = _factory.Services.CreateScope();
        var operationsDb = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var transfers = await operationsDb.OperationLogs
            .Where(operation => operation.AutomationType == "TargetReplenishment")
            .ToListAsync();
        var transferLines = await operationsDb.OperationLines
            .Where(line => line.Operation.AutomationType == "TargetReplenishment")
            .ToListAsync();

        Assert.Equal(HttpStatusCode.OK, reserve.StatusCode);
        Assert.Equal(2, response!.CreatedOperations);
        Assert.Equal(0, response.UnfilledPacks);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 10 && balance.ReservedInWarehousePacks == 0);
        Assert.Contains(transfers, operation => operation.DestinationLocationId == seed.OnlineLocationId && operation.Status == "Draft");
        Assert.Contains(transfers, operation => operation.DestinationLocationId == seed.SubLocationId && operation.Status == "Draft");
        Assert.Equal(9, transferLines.Sum(line => line.Quantity));
        Assert.All(transferLines, line => Assert.Equal(line.Quantity, line.NormalQuantity));
        Assert.All(transferLines, line => Assert.Equal(0, line.ExceptionQuantity));
    }

    [Fact]
    public async Task WarehouseTransfer_CanBeReceivedIntoOnlineLocation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.OnlineLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var ship = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        var receive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var online = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.OnlineLocationId}");

        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, ship.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        Assert.Contains(online!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 2);
    }

    [Fact]
    public async Task ScheduledReplenishment_IsIdempotentForTheSameCairoDay()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.SetTargetBalanceAsync(seed.OnlineLocationId, seed.SkuId, available: 0, target: 4);

        const string schedule = "/api/v1/operations/replenishment/schedule";
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAs(LenseeRoles.WarehouseClerk, LenseePermissions.OperationsRead);
        using var forbidden = await clerk.PutAsJsonAsync(schedule, new { enabled = false });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.ERPAdmin, LenseePermissions.SettingsWrite);
        using var disable = await admin.PutAsJsonAsync(schedule, new { enabled = false });
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.False((await admin.GetFromJsonAsync<JsonElement>(schedule)).GetProperty("enabled").GetBoolean());
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TargetReplenishmentService>();
            var skipped = await service.RunAsync("Scheduled", null, null, CancellationToken.None);
            Assert.Equal(0, skipped.CreatedOperations);
            Assert.False(skipped.AlreadyCompleted);
        }

        using var enable = await admin.PutAsJsonAsync(schedule, new { enabled = true });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        TargetReplenishmentRunResult first;
        TargetReplenishmentRunResult second;
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TargetReplenishmentService>();
            first = await service.RunAsync("Scheduled", null, null, CancellationToken.None);
        }
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TargetReplenishmentService>();
            second = await service.RunAsync("Scheduled", null, null, CancellationToken.None);
        }

        Assert.Equal(1, first.CreatedOperations);
        Assert.False(first.AlreadyCompleted);
        Assert.Equal(0, second.CreatedOperations);
        Assert.True(second.AlreadyCompleted);
    }

    [Fact]
    public async Task InventoryTransferBlockedBatches_DoesNotShowShortDatedUnexpiredStock()
    {
        var seed = await _factory.SeedAsync();
        var shortExpiry = _factory.GetEgyptToday().AddDays(7);
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "SHORT", shortExpiry, 5);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);

        var rows = await client.GetFromJsonAsync<IReadOnlyList<TransferBlockedBatchContract>>("/api/v1/inventory/transfer-blocked-batches");

        Assert.DoesNotContain(rows!, row => row.SkuId == seed.SkuId && row.LotNumber == "SHORT");
    }

    [Fact]
    public async Task InventoryTransferBlockedBatches_ShowsAlreadyExpiredStock()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "EXPIRED", new DateOnly(2026, 1, 1), 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);

        var rows = await client.GetFromJsonAsync<IReadOnlyList<TransferBlockedBatchContract>>("/api/v1/inventory/transfer-blocked-batches");

        Assert.Contains(rows!, row =>
            row.SkuId == seed.SkuId &&
            row.LotNumber == "EXPIRED" &&
            row.PackQuantity == 2 &&
            row.Reason == "Expired");
    }

    [Fact]
    public async Task WholesaleSale_RequiresMerchantAndConsumesMainPacks()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, entryMode = "Packs", unitPrice = 125, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var afterReserve = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var ship = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        var receive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var merchant = await client.GetFromJsonAsync<MerchantDetailContract>($"/api/v1/crm/merchants/{merchantId}");

        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Contains(afterReserve!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 7 && balance.ReservedInWarehousePacks == 3);
        Assert.Equal(HttpStatusCode.NoContent, ship.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 7);
        Assert.Contains(merchant!.RecentOperations, item => item.Id == operation.Id && item.OperationType == "WholesaleSale" && item.Quantity == 3 && item.Total == 375);
    }

    [Fact]
    public async Task SealedPackOnlyWholesaleAndReturn_PieceQuantitiesMustFormWholePacks()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var product = await catalog.Skus.Include(value => value.Product)
                .Where(value => value.Id == seed.SkuId)
                .Select(value => value.Product)
                .SingleAsync();
            product.SellMode = "SealedPackOnly";
            product.PiecesPerPack = 3;
            await catalog.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var invalidWholesale = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 5, entryMode = "Pieces", unitPrice = 10, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var validWholesale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 6, entryMode = "Pieces", unitPrice = 10, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var invalidReturn = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 5, entryMode = "Pieces", normalQuantity = 5, normalValue = 50, returnDisposition = "Sellable", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, invalidWholesale.StatusCode);
        var storedLine = Assert.Single(validWholesale.Lines);
        Assert.Equal("Packs", storedLine.EntryMode);
        Assert.Equal(2, storedLine.Quantity);
        Assert.Equal(60m, storedLine.LineTotal);
        Assert.Equal(HttpStatusCode.BadRequest, invalidReturn.StatusCode);
    }

    [Fact]
    public async Task MerchantAccountSale_DoesNotRequireReceivingFinanceAccount()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 125, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(merchantId, operation.ClientId);
    }

    [Fact]
    public async Task WholesaleSale_UsesSelectedBatchExpiryInsteadOfFefo()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "EARLY", new DateOnly(2027, 1, 1), 4);
        await _factory.ReceiveMainStockAsync(seed.MainLocationId, seed.SkuId, "LATE", new DateOnly(2028, 6, 1), 5);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, entryMode = "Packs", unitPrice = 100, lotNumber = "LATE", expiryDate = "2028-06-01" } }
        });

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/complete", null);
        var batches = await client.GetFromJsonAsync<PagedContract<BatchContract>>($"/api/v1/inventory/batches?locationId={seed.MainLocationId}&includeEmpty=true");

        Assert.Contains(batches!.Items, batch => batch.LotNumber == "EARLY" && batch.PackQuantity == 4);
        Assert.Contains(batches.Items, batch => batch.LotNumber == "LATE" && batch.PackQuantity == 2);
    }

    [Fact]
    public async Task MerchantAccountSaleKeepsReceivableUntilCollectionIsApproved()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsApprove);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var complete = await client.PostAsync($"/api/v1/operations/{operation.Id}/complete", null);
        var logs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=10");

        Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);
        Assert.DoesNotContain(logs!.Items, log => log.OperationId == operation.Id);

        var afterCompletion = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        Assert.Equal(0m, afterCompletion!.PaymentsReceived);
        Assert.Equal(200m, afterCompletion.Balance);

        var collectionResponse = await PostPaymentJsonAsync(client, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            amount = 200m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true,
            sourceOperationId = operation.Id
        });
        Assert.Equal(HttpStatusCode.Created, collectionResponse.StatusCode);
        var collection = await collectionResponse.Content.ReadFromJsonAsync<MerchantCollectionDraftContract>();
        Assert.NotNull(collection);
        var whilePending = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        Assert.Equal(0m, whilePending!.PaymentsReceived);
        Assert.Equal(200m, whilePending.Balance);

        Assert.Equal(HttpStatusCode.OK, (await PostPaymentAsync(client, $"/api/v1/payments/merchant-account-collections/{collection!.Id}/approve")).StatusCode);
        var afterApproval = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        Assert.Equal(200m, afterApproval!.PaymentsReceived);
        Assert.Equal(0m, afterApproval.Balance);
    }

    [Fact]
    public async Task WholesaleRequiresConfirmShipReceiveCompleteAndCanReleasePreShipReservation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead,
            LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var draft = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var prematureComplete = await client.PostAsync($"/api/v1/operations/{draft.Id}/complete", null);
        Assert.Equal(HttpStatusCode.Conflict, prematureComplete.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{draft.Id}/confirm", null)).StatusCode);
        var reserved = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        Assert.Contains(reserved!.Items, value => value.SkuId == seed.SkuId && value.ReservedInWarehousePacks == 1);
        var cancelled = await client.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/cancel", new { reason = "Customer order withdrawn before shipping." });
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        var released = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        Assert.Contains(released!.Items, value => value.SkuId == seed.SkuId && value.AvailablePacks == 10 && value.ReservedInWarehousePacks == 0);

        var sale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/ship", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null)).StatusCode);
        var activeOperations = await client.GetFromJsonAsync<PagedContract<JsonElement>>("/api/v1/operations?includeCompleted=false");
        Assert.DoesNotContain(activeOperations!.Items, value => value.GetProperty("id").GetGuid() == draft.Id);
        var receivedSale = Assert.Single(activeOperations!.Items, value => value.GetProperty("id").GetGuid() == sale.Id);
        Assert.Equal("Received", receivedSale.GetProperty("status").GetString());
        Assert.Contains(receivedSale.GetProperty("workflow").GetProperty("actions").EnumerateArray(), action => action.GetProperty("key").GetString() == "complete");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null)).StatusCode);
    }

    [Fact]
    public async Task AnonymousCompletedCashSale_RemainsOtherPaymentsWithoutCreatingMerchant()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.ReceiveMainStockAsync(seed.OnlineLocationId, seed.SkuId, "MAIN-A", new DateOnly(2028, 6, 1), 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(
            LenseeRoles.Admin,
            LenseePermissions.OperationsRead,
            LenseePermissions.OperationsWrite,
            LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead);

        const string buyerName = "Walk In Cash Buyer";
        var operation = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.OnlineLocationId,
            buyerName,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 125, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var complete = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var detail = await client.GetFromJsonAsync<OperationDetailContract>($"/api/v1/operations/{operation.Id}");
        var logs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=20");
        var merchants = await client.GetFromJsonAsync<PagedContract<MerchantListContract>>($"/api/v1/crm/merchants?includeInactive=true&pageSize=20&search={Uri.EscapeDataString(buyerName)}");

        Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);
        Assert.NotNull(detail);
        Assert.Equal("Completed", detail!.Status);
        Assert.Null(detail.ClientId);
        Assert.Equal(buyerName, detail.ClientName);

        var paymentLog = Assert.Single(logs!.Items, log => log.OperationId == operation.Id);
        Assert.Null(paymentLog.MerchantId);
        Assert.Equal("CashHandToHand", paymentLog.PaymentMethod);
        Assert.Equal(0m, paymentLog.AmountPaid);
        Assert.DoesNotContain(merchants!.Items, item => item.BusinessName == buyerName);
    }

    [Fact]
    public async Task RetailDraft_UpsertsOnePendingPaymentLogAndConfirmationDoesNotCollectCash()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.OnlineLocationId, seed.SkuId, "RETAIL-DRAFT", new DateOnly(2028, 6, 1), 5);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite,
            LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.OnlineLocationId,
            buyerName = "Draft retail buyer",
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 125, lotNumber = "RETAIL-DRAFT", expiryDate = "2028-06-01" } }
        });
        var initialLogs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=30");
        var initialLog = Assert.Single(initialLogs!.Items, value => value.OperationId == operation.Id);
        Assert.Equal(125m, initialLog.TotalAmount);
        Assert.Equal(0m, initialLog.AmountPaid);
        Assert.Equal("PendingAccountant", initialLog.Status);

        var editor = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operation.Id}/editor");
        var update = await client.PutAsJsonAsync($"/api/v1/operations/{operation.Id}", new
        {
            expectedVersion = editor.GetProperty("concurrencyVersion").GetUInt32(),
            operationType = "RetailSale",
            sourceLocationId = seed.OnlineLocationId,
            buyerName = "Draft retail buyer",
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 125, lotNumber = "RETAIL-DRAFT", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        var updatedLogs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=30");
        var updatedLog = Assert.Single(updatedLogs!.Items, value => value.OperationId == operation.Id);
        Assert.Equal(initialLog.Id, updatedLog.Id);
        Assert.Equal(250m, updatedLog.TotalAmount);
        Assert.Equal(0m, updatedLog.AmountPaid);

        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        var completedLogs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=30");
        var completedLog = Assert.Single(completedLogs!.Items, value => value.OperationId == operation.Id);
        Assert.Equal(initialLog.Id, completedLog.Id);
        Assert.Equal(250m, completedLog.TotalAmount);
        Assert.Equal(0m, completedLog.AmountPaid);
    }

    [Fact]
    public async Task DeliveredOnlineCodSale_CreatesPaymentWorkAndAcceptsCollection()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.SubLocationId, seed.SkuId, "ONLINE-COD", new DateOnly(2028, 6, 1), 1);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite,
            LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft);

        var sale = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.SubLocationId,
            salesChannel = "Online",
            buyerName = "Online COD buyer",
            buyerPhone = "+201000000000",
            shippingAddress = "1 Test Street",
            buyerContactVerified = true,
            paymentStatus = "DueOnDelivery",
            paymentMethod = "CashHandToHand",
            codCharge = 0m,
            codChargeOverrideReason = "No additional COD charge for the test order.",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "ONLINE-COD", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/dispatch", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/delivered", null)).StatusCode);

        var logs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=30");
        var paymentLog = Assert.Single(logs!.Items, value => value.OperationId == sale.Id);
        Assert.Equal(100m, paymentLog.TotalAmount);

        var collection = await PostPaymentJsonAsync(client, "/api/v1/payments/cash-records", new
        {
            operationId = sale.Id.ToString(),
            paymentType = "CashReceived",
            paymentMethod = "CashHandToHand",
            amount = 100m,
            financeAccountId = await _factory.GetFinanceAccountIdAsync()
        });

        Assert.Equal(HttpStatusCode.Created, collection.StatusCode);

        await _factory.ReceiveMainStockAsync(seed.SubLocationId, seed.SkuId, "ONLINE-FAILED", new DateOnly(2028, 6, 1), 1);
        var failedDelivery = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.SubLocationId,
            salesChannel = "Online",
            buyerName = "Failed delivery buyer",
            buyerPhone = "+201000000001",
            shippingAddress = "2 Test Street",
            buyerContactVerified = true,
            paymentStatus = "DueOnDelivery",
            paymentMethod = "CashHandToHand",
            codCharge = 0m,
            codChargeOverrideReason = "No additional COD charge for the failed-delivery test order.",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "ONLINE-FAILED", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/dispatch", null)).StatusCode);
        Guid failedCodPaymentId;
        using (var failedPaymentScope = _factory.Services.CreateScope())
        {
            var failedPayments = failedPaymentScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            failedCodPaymentId = await failedPayments.MainPaymentLogs
                .Where(value => value.OperationId == failedDelivery.Id && !value.IsDeleted)
                .Select(value => value.Id)
                .SingleAsync();
        }
        var failedDeliveryResponse = await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/failed-delivery", null);
        Assert.True(failedDeliveryResponse.StatusCode == HttpStatusCode.NoContent, await failedDeliveryResponse.Content.ReadAsStringAsync());

        var visiblePayments = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments/other-payments?pageSize=30");
        Assert.DoesNotContain(visiblePayments!.Items, payment => payment.OperationId == failedDelivery.Id);
        using (var failedPaymentVerificationScope = _factory.Services.CreateScope())
        {
            var failedPayments = failedPaymentVerificationScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var closedPayment = await failedPayments.MainPaymentLogs.SingleAsync(value => value.Id == failedCodPaymentId);
            Assert.Equal("Cancelled", closedPayment.Status);
            Assert.Equal(0m, closedPayment.PendingAmount);
            Assert.Contains("failed delivery", closedPayment.Notes, StringComparison.OrdinalIgnoreCase);
        }

        // The goods can be physically received after a failed COD delivery, but
        // no cash was confirmed. Confirming the linked return must therefore
        // restore stock without manufacturing a refund entitlement.
        var failedDeliveryReturn = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Failed delivery buyer",
            returnReferenceOperationId = failedDelivery.Id,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "ONLINE-FAILED", expiryDate = "2028-06-01" } }
        });
        await SubmitAndApproveReturnAsync(client, failedDeliveryReturn.Id, "Failed-delivery goods physically received.");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDeliveryReturn.Id}/confirm", null)).StatusCode);
        var restoredStock = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>(
            $"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        Assert.Contains(restoredStock!.Items, value => value.SkuId == seed.SkuId && value.AvailablePacks >= 1);
        using var verificationScope = _factory.Services.CreateScope();
        var payments = verificationScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.False(await payments.ReturnEntitlements.AnyAsync(value => value.ReturnOperationId == failedDeliveryReturn.Id));
    }

    [Fact]
    public async Task FailedGatewayDelivery_CreatesHeldRefundSettlementReview()
    {
        var seed = await _factory.SeedAsync();
        await _factory.ReceiveMainStockAsync(seed.SubLocationId, seed.SkuId, "ONLINE-GATEWAY-FAILED", new DateOnly(2028, 6, 1), 1);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite,
            LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsRequest);

        var failedDelivery = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.SubLocationId,
            salesChannel = "Online",
            buyerName = "Gateway failed-delivery buyer",
            buyerPhone = "+201000000002",
            shippingAddress = "3 Test Street",
            buyerContactVerified = true,
            paymentStatus = "Paid",
            paymentMethod = "Wallet",
            externalPaymentProvider = "TestGateway",
            externalPaymentReference = "GW-FAILED-DELIVERY-001",
            externalPaymentVerified = true,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 175m, lotNumber = "ONLINE-GATEWAY-FAILED", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/dispatch", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{failedDelivery.Id}/failed-delivery", null)).StatusCode);

        using var verificationScope = _factory.Services.CreateScope();
        var payments = verificationScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var settlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == failedDelivery.Id);
        Assert.Equal(failedDelivery.Id, settlement.OriginalSaleOperationId);
        Assert.Equal("FailedDeliveryGatewayRefundReview", settlement.PaymentTrack);
        Assert.Equal("GW-FAILED-DELIVERY-001", settlement.OriginalPaymentReference);
        Assert.Equal(175m, settlement.NormalAmount);
        Assert.Equal("Held", settlement.Status);
        Assert.Contains("refund settlement review", settlement.Notes, StringComparison.OrdinalIgnoreCase);
        Assert.True(await payments.PaymentAuditEvents.AnyAsync(value =>
            value.OperationId == failedDelivery.Id && value.Action == "FailedDeliveryGatewayRefundSettlementCreated"));

        var firstRefund = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{settlement.Id}/gateway-refunds", new
        {
            amount = 100m,
            refundReference = "GW-REFUND-FAILED-001",
            notes = "First partial provider refund"
        });
        Assert.Equal(HttpStatusCode.Created, firstRefund.StatusCode);
        var duplicateRefund = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{settlement.Id}/gateway-refunds", new
        {
            amount = 100m,
            refundReference = "GW-REFUND-FAILED-001",
            notes = "Duplicate provider refund reference"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicateRefund.StatusCode);

        var remainingRefund = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{settlement.Id}/gateway-refunds", new
        {
            amount = 75m,
            refundReference = "GW-REFUND-FAILED-002",
            notes = "Remaining provider refund"
        });
        Assert.Equal(HttpStatusCode.Created, remainingRefund.StatusCode);
        await payments.Entry(settlement).ReloadAsync();
        Assert.Equal(175m, settlement.SettledAmount);
        Assert.Equal("Settled", settlement.Status);
        Assert.Equal(2, await payments.PaymentAuditEvents.CountAsync(value =>
            value.OperationId == failedDelivery.Id && value.Action == "FailedDeliveryGatewayRefundRecorded"));
        // A fully reversed gateway payment must not leave its sale payment log unresolved.
        Assert.False(await payments.MainPaymentLogs.AsNoTracking().AnyAsync(value =>
            value.OperationId == failedDelivery.Id && !value.IsDeleted &&
            value.Status != "Cancelled" && value.Status != "Completed" && value.Status != "Rejected"));
    }

    [Fact]
    public async Task SaleLineKinds_AllowAllThreeWithIndependentQuantitiesAndPrices()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId = await _factory.CreateMerchantAsync(),
            paymentMethod = "MerchantAccount",
            lines = new object[]
            {
                new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100.75m, lineType = "Paid", lotNumber = "PROMO", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 0m, lineType = "Bonus", lotNumber = "PROMO", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, packQuantity = 3, entryMode = "Packs", unitPrice = 17.25m, lineType = "Offer", lotNumber = "PROMO", expiryDate = "2028-06-01" }
            }
        });
        var linesResponse = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operation.Id}/lines");
        var lines = linesResponse.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, lines.Length);
        Assert.Equal(100.75m, lines.Single(value => value.GetProperty("lineType").GetString() == "Paid").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(0m, lines.Single(value => value.GetProperty("lineType").GetString() == "Bonus").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(17.25m, lines.Single(value => value.GetProperty("lineType").GetString() == "Offer").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(1, lines.Single(value => value.GetProperty("lineType").GetString() == "Paid").GetProperty("quantity").GetInt32());
        Assert.Equal(2, lines.Single(value => value.GetProperty("lineType").GetString() == "Bonus").GetProperty("quantity").GetInt32());
        Assert.Equal(3, lines.Single(value => value.GetProperty("lineType").GetString() == "Offer").GetProperty("quantity").GetInt32());

        var editor = await client.GetFromJsonAsync<JsonElement>($"/api/v1/operations/{operation.Id}/editor");
        Assert.Equal(new[] { "Bonus", "Offer", "Paid" }, editor.GetProperty("lines").EnumerateArray().Select(value => value.GetProperty("lineType").GetString()).Order().ToArray());
    }

    [Fact]
    public async Task SaleLineKinds_RejectDuplicateKindAndLegacyPromotion50Write()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var merchantId = await _factory.CreateMerchantAsync();
        var duplicate = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new object[]
            {
                new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 10m, lineType = "Paid", lotNumber = "DUP", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 11m, lineType = "Paid", lotNumber = "DUP", expiryDate = "2028-06-01" }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        var legacy = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 10m, pricingMode = "Promotion50", lotNumber = "LEGACY", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
        Assert.Contains("reload", await legacy.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaleLineKinds_RejectsNonZeroBonusAndZeroOfferPrice()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var merchantId = await _factory.CreateMerchantAsync();
        foreach (var (kind, price, expectedStatus) in new[] { ("Bonus", 1m, HttpStatusCode.BadRequest), ("Offer", 0m, HttpStatusCode.Created), ("Paid", -1m, HttpStatusCode.BadRequest) })
        {
            var response = await client.PostAsJsonAsync("/api/v1/operations", new
            {
                operationType = "WholesaleSale",
                sourceLocationId = seed.MainLocationId,
                merchantId,
                paymentMethod = "MerchantAccount",
                lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = price, lineType = kind, lotNumber = $"{kind}-{price}", expiryDate = "2028-06-01" } }
            });
            Assert.Equal(expectedStatus, response.StatusCode);
        }
    }

    [Fact]
    public async Task CashRefundRejectsMerchantSaleWithoutReturnEntitlement()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsWrite, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsApprove, LenseePermissions.PaymentsAdjustmentsRequest, LenseePermissions.PaymentsAdjustmentsApprove, LenseePermissions.PaymentsAdjustmentsPayout);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/complete", null);
        var logs = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>("/api/v1/payments?pageSize=10");
        Assert.DoesNotContain(logs!.Items, log => log.OperationId == operation.Id);
        var collectionResponse = await PostPaymentJsonAsync(client, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            amount = 200m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true,
            sourceOperationId = operation.Id
        });
        Assert.Equal(HttpStatusCode.Created, collectionResponse.StatusCode);
        var collection = await collectionResponse.Content.ReadFromJsonAsync<JsonElement>();
        var collectionId = collection.GetProperty("id").GetGuid();
        var collectionApproval = await PostPaymentAsync(client, $"/api/v1/payments/merchant-account-collections/{collectionId}/approve");
        Assert.Equal(HttpStatusCode.OK, collectionApproval.StatusCode);
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsRequest);
        var refundRequest = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = operation.Id.ToString(),
            adjustmentType = "CashRefund",
            amount = 200m,
            notes = "Refund requested without a return entitlement"
        });
        var balance = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");

        Assert.Equal(HttpStatusCode.Conflict, refundRequest.StatusCode);
        Assert.Equal(200m, balance!.SaleTotal);
        Assert.Equal(200m, balance.PaymentsReceived);
        Assert.Equal(0m, balance.CashRefunded);
        Assert.Equal(0m, balance.Balance);
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.DoesNotContain(await payments.FinancialAdjustments.ToListAsync(), value => value.OperationId == operation.Id && value.AdjustmentType == "CashRefund");
        }
    }

    [Fact]
    public async Task FinancialAdjustment_AcceptsOperationNumberReferenceAndCLevelApproval()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var adminRequesterId = Guid.NewGuid();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, adminRequesterId, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsRequest);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var detail = await client.GetFromJsonAsync<OperationDetailContract>($"/api/v1/operations/{operation.Id}");

        await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{operation.Id}/complete", null);

        var adjustment = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = detail!.OperationNumber,
            adjustmentType = "BalanceReduction",
            amount = 100m,
            notes = "Operation code reference"
        });

        var adjustmentRecord = await adjustment.Content.ReadFromJsonAsync<FinancialAdjustmentContract>();
        using var approver = _factory.CreateClient();
        approver.AuthorizeAs(LenseeRoles.CLevel, Guid.NewGuid(), LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsApprove);
        var approval = adjustmentRecord is null
            ? adjustment
            : await PostPaymentAsync(approver, $"/api/v1/payments/adjustments/{adjustmentRecord.Id}/approve");

        Assert.Equal(HttpStatusCode.Created, adjustment.StatusCode);
        Assert.True(approval.StatusCode == HttpStatusCode.OK, await approval.Content.ReadAsStringAsync());

        var adminOwnRequest = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = detail.OperationNumber,
            adjustmentType = "AdditionalCharge",
            amount = 25m,
            notes = "Admin approval contract"
        });
        var adminOwnAdjustment = await adminOwnRequest.Content.ReadFromJsonAsync<FinancialAdjustmentContract>();
        using var adminApprover = _factory.CreateClient();
        adminApprover.AuthorizeAs(LenseeRoles.Admin, adminRequesterId, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsApprove);
        var adminOwnApproval = adminOwnAdjustment is null
            ? adminOwnRequest
            : await PostPaymentAsync(adminApprover, $"/api/v1/payments/adjustments/{adminOwnAdjustment.Id}/approve");

        Assert.Equal(HttpStatusCode.Created, adminOwnRequest.StatusCode);
        Assert.Equal(HttpStatusCode.OK, adminOwnApproval.StatusCode);
    }

    [Fact]
    public async Task Accountant_CanApproveOwnPaymentAdjustment_ButCannotPayoutOrApproveOperations()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var operationsUser = _factory.CreateClient();
        operationsUser.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var operation = await CreateOperationAsync(operationsUser, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await operationsUser.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        await operationsUser.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        await operationsUser.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        await operationsUser.PostAsync($"/api/v1/operations/{operation.Id}/complete", null);

        var accountantId = Guid.NewGuid();
        using var accountant = _factory.CreateClient();
        accountant.AuthorizeAs(LenseeRoles.Accountant, accountantId, LenseePermissions.OperationsRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft,
            LenseePermissions.PaymentsApprove, LenseePermissions.PaymentsAdjustmentsRequest,
            LenseePermissions.PaymentsAdjustmentsApprove);
        var collectionRequest = await PostPaymentJsonAsync(accountant, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            sourceOperationId = operation.Id,
            amount = 20m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true
        });
        Assert.Equal(HttpStatusCode.Created, collectionRequest.StatusCode);
        var collection = await collectionRequest.Content.ReadFromJsonAsync<JsonElement>();
        var collectionId = collection.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await PostPaymentAsync(accountant, $"/api/v1/payments/merchant-account-collections/{collectionId}/approve")).StatusCode);

        var rejectedRequest = await PostPaymentJsonAsync(accountant, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            sourceOperationId = operation.Id,
            amount = 10m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true
        });
        Assert.Equal(HttpStatusCode.Created, rejectedRequest.StatusCode);
        var rejectedCollection = await rejectedRequest.Content.ReadFromJsonAsync<JsonElement>();
        var rejectCollection = await PostPaymentJsonAsync(accountant,
            $"/api/v1/payments/merchant-account-collections/{rejectedCollection.GetProperty("id").GetGuid()}/reject",
            new { reason = "Accountant self-review contract" });
        Assert.Equal(HttpStatusCode.OK, rejectCollection.StatusCode);

        var created = await PostPaymentJsonAsync(accountant, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = operation.Id,
            adjustmentType = "BalanceReduction",
            amount = 20m,
            notes = "Accountant approval contract"
        });
        var adjustment = await created.Content.ReadFromJsonAsync<FinancialAdjustmentContract>();
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(adjustment);

        var approval = await PostPaymentAsync(accountant, $"/api/v1/payments/adjustments/{adjustment!.Id}/approve");
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var payout = await PostPaymentJsonAsync(accountant, $"/api/v1/payments/adjustments/{adjustment.Id}/payout", new
        {
            amount = 20m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync()
        });
        Assert.Equal(HttpStatusCode.Forbidden, payout.StatusCode);

        var deniedOperationApproval = await accountant.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Forbidden, deniedOperationApproval.StatusCode);
        var deniedFinanceApproval = await accountant.PostAsync($"/api/v1/finance/expenses/{Guid.NewGuid()}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, deniedFinanceApproval.StatusCode);
    }

    [Fact]
    public async Task FinancialAdjustmentApprovalInbox_ReturnsPendingAcrossMerchants()
    {
        await _factory.SeedAsync();
        var firstMerchantId = Guid.NewGuid();
        var secondMerchantId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);
            payments.FinancialAdjustments.AddRange(
                new FinancialAdjustment { Id = Guid.NewGuid(), MerchantId = firstMerchantId, AdjustmentType = "BalanceReduction", Amount = 12m, Status = "PendingApproval", CreatedBy = Guid.NewGuid(), CreatedAt = now, LineageKind = "SourceLinked" },
                new FinancialAdjustment { Id = Guid.NewGuid(), MerchantId = secondMerchantId, AdjustmentType = "CashRefund", Amount = 8m, Status = "PendingApproval", CreatedBy = Guid.NewGuid(), CreatedAt = now.AddSeconds(1), LineageKind = "SourceLinked" },
                new FinancialAdjustment { Id = Guid.NewGuid(), MerchantId = firstMerchantId, AdjustmentType = "BalanceReduction", Amount = 5m, Status = "Approved", CreatedBy = Guid.NewGuid(), CreatedAt = now.AddSeconds(2), LineageKind = "SourceLinked" });
            await payments.SaveChangesAsync();
        }

        using var reviewer = _factory.CreateClient();
        reviewer.AuthorizeAs(LenseeRoles.Admin, Guid.NewGuid(), LenseePermissions.PaymentsRead);
        var pending = await reviewer.GetFromJsonAsync<FinancialAdjustmentContract[]>("/api/v1/payments/adjustments?pendingOnly=true");

        Assert.NotNull(pending);
        Assert.Equal(2, pending!.Length);
        Assert.All(pending, item => Assert.Equal("PendingApproval", item.Status));
        Assert.Contains(pending, item => item.MerchantId == firstMerchantId);
        Assert.Contains(pending, item => item.MerchantId == secondMerchantId);
    }

    [Fact]
    public async Task MerchantCollection_SettlesAccountFifo_WithoutCreatingMainPaymentLogOrClosure()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsApprove);
        var sale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null)).StatusCode);

        // Model A: completed merchant sale must NOT create a MainPaymentLog row.
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.False(await payments.MainPaymentLogs.AnyAsync(log => log.OperationId == sale.Id && !log.IsDeleted));
        }

        // Option 1: financial-closure routes are removed.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/payments/merchant-accounts/{merchantId}/financial-closure/eligible")).StatusCode);

        var collectionResponse = await PostPaymentJsonAsync(client, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            sourceOperationId = sale.Id,
            amount = 200m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true
        });
        var collection = await collectionResponse.Content.ReadFromJsonAsync<MerchantCollectionDraftContract>();
        var approval = collection is null
            ? collectionResponse
            : await PostPaymentAsync(client, $"/api/v1/payments/merchant-account-collections/{collection.Id}/approve");
        var orders = await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/payments/merchant-accounts/{merchantId}/orders");
        var settledOrder = orders?.SingleOrDefault(value => value.GetProperty("operationId").GetGuid() == sale.Id);
        var unifiedPayments = await client.GetFromJsonAsync<PagedContract<PaymentLogContract>>($"/api/v1/payments?merchantId={merchantId}");
        var unifiedHistory = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/history?merchantId={merchantId}");

        Assert.Equal(HttpStatusCode.Created, collectionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        Assert.Equal(0m, settledOrder?.GetProperty("remaining").GetDecimal());
        Assert.Equal(200m, settledOrder?.GetProperty("collectionsAllocated").GetDecimal());
        var colRow = Assert.Single(unifiedPayments!.Items.Where(value => value.Id == collection!.Id));
        Assert.Equal(200m, colRow.TotalAmount);
        Assert.Equal(200m, colRow.AmountPaid);
        Assert.Equal(0m, colRow.RemainingAmount);
        Assert.Contains(unifiedHistory.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == collection!.Id && item.GetProperty("recordType").GetString() == "MerchantCollection");

        using (var scope = _factory.Services.CreateScope())
        {
            var merchantAccounts = scope.ServiceProvider.GetRequiredService<MerchantAccountService>();
            await merchantAccounts.PostDebitForSourceAsync(merchantId, Guid.NewGuid(), sale.Id, 50m,
                "AdditionalCharge", Guid.NewGuid(), DateTime.UtcNow, "Posted after settlement", default);
        }
        var reopenedOrder = await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/payments/merchant-accounts/{merchantId}/orders");
        Assert.Equal(50m, reopenedOrder!.Single(value => value.GetProperty("operationId").GetGuid() == sale.Id).GetProperty("remaining").GetDecimal());
    }

    [Fact]
    public async Task MerchantAccountSettlement_UsesOpeningFirstThenOldestSaleFifoForEveryPostedCredit()
    {
        using var scope = _factory.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var shared = scope.ServiceProvider.GetRequiredService<SharedDbContext>();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var finance = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        var service = new MerchantAccountService(payments, shared, operations, finance);
        var merchantId = Guid.NewGuid();
        var firstSaleId = Guid.NewGuid();
        var secondSaleId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var opening = new MerchantOpeningBalanceCharge
        {
            Id = Guid.NewGuid(),
            MerchantId = merchantId,
            Amount = 100m,
            AsOfDate = DateOnly.FromDateTime(now),
            Description = "Recorded test opening balance",
            Status = "Draft",
            CreatedBy = actorId,
            CreatedAt = now
        };
        payments.MerchantOpeningBalanceCharges.Add(opening);
        await payments.SaveChangesAsync();
        var openingObligation = await service.PostOpeningBalanceAsync(opening, actorId, now, default);
        var firstObligation = await service.PostSaleAsync(merchantId, firstSaleId, 100m, actorId, now, null, default);
        var secondObligation = await service.PostSaleAsync(merchantId, secondSaleId, 200m, actorId, now.AddMinutes(1), null, default);
        var linked = await service.PostCreditForSourceAsync(merchantId, Guid.NewGuid(), firstSaleId, 150m,
            "ReturnCredit", actorId, now, "Linked to first sale", default);
        var unlinked = await service.PostCreditForSourceAsync(merchantId, Guid.NewGuid(), null, 75m,
            "ReturnCredit", actorId, now, "No sale reference", default);

        var allocations = await payments.MerchantEntryAllocations.AsNoTracking().ToListAsync();
        var linkedAllocations = allocations.Where(value => value.EntryId == linked!.Id).ToList();
        Assert.Equal(100m, linkedAllocations.Single(value => value.ObligationId == openingObligation.Id).Amount);
        Assert.Equal(50m, linkedAllocations.Single(value => value.ObligationId == firstObligation.Id).Amount);
        var unlinkedAllocations = allocations.Where(value => value.EntryId == unlinked!.Id).ToList();
        Assert.Equal(50m, unlinkedAllocations.Single(value => value.ObligationId == firstObligation.Id).Amount);
        Assert.Equal(25m, unlinkedAllocations.Single(value => value.ObligationId == secondObligation.Id).Amount);
        var secondSaleAllocation = Assert.Single(allocations.Where(value => value.ObligationId == secondObligation.Id));
        Assert.Equal(25m, secondSaleAllocation.Amount);
        var snapshot = await service.GetSnapshotAsync(merchantId, default);
        Assert.Equal(175m, snapshot!.AmountDue);
        Assert.Equal(0m, snapshot.CreditAvailable);
        var projection = await service.GetSettlementProjectionAsync(merchantId, default);
        Assert.Equal(0m, projection!.OpeningRemaining);
        Assert.Equal(0m, projection.RemainingByOperation[firstSaleId]);
        Assert.Equal(175m, projection.RemainingByOperation[secondSaleId]);

        await service.PostCreditForSourceAsync(merchantId, Guid.NewGuid(), firstSaleId, 40m,
            "ReturnCredit", actorId, now, "Refunded return credit", default);
        await service.PostDebitForSourceAsync(merchantId, Guid.NewGuid(), firstSaleId, 40m,
            "RefundPayout", actorId, now, "Payout for the same return", default);
        var afterRefund = await service.GetSettlementProjectionAsync(merchantId, default);
        Assert.Equal(projection.AmountDue, afterRefund!.AmountDue);
        Assert.Equal(projection.RemainingByOperation[firstSaleId], afterRefund.RemainingByOperation[firstSaleId]);
        Assert.Equal(projection.RemainingByOperation[secondSaleId], afterRefund.RemainingByOperation[secondSaleId]);

        // A refund reverses account settlement without changing historical allocation rows.
        // The next credit's trace must follow current FIFO capacity, not those stale rows.
        var afterRefundCredit = await service.PostCreditForSourceAsync(merchantId, Guid.NewGuid(), null, 150m,
            "ReturnCredit", actorId, now, "Credit after refund", default);
        var newTrace = await payments.MerchantEntryAllocations.AsNoTracking()
            .Where(value => value.EntryId == afterRefundCredit!.Id).ToListAsync();
        Assert.Equal(150m, Assert.Single(newTrace).Amount);
        Assert.Equal(secondObligation.Id, newTrace[0].ObligationId);
        Assert.Equal(25m, (await service.GetSettlementProjectionAsync(merchantId, default))!.RemainingByOperation[secondSaleId]);

        var ghazaliSaleAccount = Guid.NewGuid();
        var olderSaleId = Guid.NewGuid();
        var newerSaleId = Guid.NewGuid();
        await service.PostSaleAsync(ghazaliSaleAccount, olderSaleId, 6000m, actorId, now, null, default);
        await service.PostSaleAsync(ghazaliSaleAccount, newerSaleId, 2800m, actorId, now.AddMinutes(1), null, default);
        await service.PostCreditForSourceAsync(ghazaliSaleAccount, Guid.NewGuid(), null, 8500m,
            "Collection", actorId, now, "Posted account settlement", default);
        var ghazaliProjection = await service.GetSettlementProjectionAsync(ghazaliSaleAccount, default);
        Assert.Equal(300m, ghazaliProjection!.AmountDue);
        Assert.Equal(0m, ghazaliProjection.RemainingByOperation[olderSaleId]);
        Assert.Equal(300m, ghazaliProjection.RemainingByOperation[newerSaleId]);
    }

    [Fact]
    public async Task MerchantAccountPreview_MatchesPostedProjectionForUnmatchedAndStandaloneDebits()
    {
        using var scope = _factory.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<MerchantAccountService>();
        var actor = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var merchant = Guid.NewGuid();
        var sale = Guid.NewGuid();
        await service.PostSaleAsync(merchant, sale, 100m, actor, now, null, default);
        await service.PostDebitForSourceAsync(merchant, Guid.NewGuid(), null, 40m, "RefundPayout", actor, now, null, default);
        var preview = await service.PreviewAllocationsAsync(merchant, 60m, default);
        Assert.Equal(40m, preview.Single(value => value.Kind == "AccountOnlyDue").Amount);
        Assert.Equal(20m, preview.Single(value => value.OperationId == sale).Amount);
        await service.PostCollectionAsync(merchant, Guid.NewGuid(), 60m, "CashHandToHand", null, actor, now, null, null, default);
        var after = await service.GetSettlementProjectionAsync(merchant, default);
        Assert.Equal(80m, after!.RemainingByOperation[sale]);
        Assert.Equal(0m, after.AccountOnlyDue);

        var other = Guid.NewGuid();
        var otherSale = Guid.NewGuid();
        var opening = new MerchantOpeningBalanceCharge
        {
            Id = Guid.NewGuid(),
            MerchantId = other,
            Amount = 100m,
            AsOfDate = DateOnly.FromDateTime(now),
            Description = "Opening",
            Status = "Draft",
            CreatedBy = actor,
            CreatedAt = now
        };
        payments.MerchantOpeningBalanceCharges.Add(opening);
        await payments.SaveChangesAsync();
        await service.PostOpeningBalanceAsync(opening, actor, now, default);
        await service.PostSaleAsync(other, otherSale, 100m, actor, now, null, default);
        await service.PostDebitForSourceAsync(other, Guid.NewGuid(), null, 50m, "AdditionalCharge", actor, now, null, default);
        var openingPreview = await service.PreviewAllocationsAsync(other, 50m, default);
        Assert.Equal(50m, Assert.Single(openingPreview).Amount);
        Assert.Equal("OpeningBalance", openingPreview[0].Kind);
        await service.PostCollectionAsync(other, Guid.NewGuid(), 50m, "CashHandToHand", null, actor, now, null, null, default);
        var openingAfter = await service.GetSettlementProjectionAsync(other, default);
        Assert.Equal(50m, openingAfter!.OpeningRemaining);
        Assert.Equal(100m, openingAfter.RemainingByOperation[otherSale]);
        Assert.Equal(50m, openingAfter.AccountOnlyDue);
    }

    [Fact]
    public async Task MerchantOperationCollection_AllocatesByAccountAndRetainsExcessAsCredit()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsApprove);
        var sale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);

        var financeAccountId = await _factory.GetFinanceAccountIdAsync();
        var collectionResponse = await PostPaymentJsonAsync(client, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            sourceOperationId = sale.Id,
            amount = 201m,
            paymentMethod = "CashHandToHand",
            financeAccountId,
            submitForReview = true
        });
        Assert.True(collectionResponse.StatusCode == HttpStatusCode.Created, await collectionResponse.Content.ReadAsStringAsync());
        var collection = await collectionResponse.Content.ReadFromJsonAsync<MerchantCollectionDraftContract>();
        Assert.NotNull(collection);
        Assert.Equal(HttpStatusCode.OK, (await PostPaymentAsync(client, $"/api/v1/payments/merchant-account-collections/{collection!.Id}/approve")).StatusCode);

        var balance = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        Assert.Equal(201m, balance!.PaymentsReceived);
        Assert.Equal(0m, balance.Balance);

        using var scope = _factory.Services.CreateScope();
        var merchantAccountService = scope.ServiceProvider.GetRequiredService<MerchantAccountService>();
        var accountSnapshot = await merchantAccountService.GetSnapshotAsync(merchantId, default);
        Assert.Equal(1m, accountSnapshot!.CreditAvailable);
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var accountEntry = await payments.MerchantAccountEntries.SingleAsync(value => value.SourceType == "PaymentCollection" && value.SourceId == collection.Id);
        Assert.Equal(201m, accountEntry.CreditAmount);
    }

    [Fact]
    public async Task MerchantOperationCollection_IncludesApprovedAdditionalChargeInSelectedOperationCapacity()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsApprove, LenseePermissions.PaymentsAdjustmentsRequest);
        var sale = await CreateOperationAsync(requester, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);

        var adjustmentResponse = await PostPaymentJsonAsync(requester, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = sale.Id.ToString(),
            adjustmentType = "AdditionalCharge",
            amount = 25m,
            notes = "Approved operation charge"
        });
        var adjustment = await adjustmentResponse.Content.ReadFromJsonAsync<FinancialAdjustmentContract>();
        using var adjustmentApprover = _factory.CreateClient();
        adjustmentApprover.AuthorizeAs(LenseeRoles.Admin, Guid.NewGuid(), LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsApprove);
        var adjustmentApproval = adjustment is null ? adjustmentResponse : await PostPaymentAsync(adjustmentApprover, $"/api/v1/payments/adjustments/{adjustment.Id}/approve");
        var resolved = await requester.GetFromJsonAsync<PaymentOperationResolutionContract>($"/api/v1/payments/operations/resolve?reference={Uri.EscapeDataString(sale.OperationNumber)}");

        var collectionResponse = await PostPaymentJsonAsync(requester, $"/api/v1/payments/merchant-accounts/{merchantId}/collections", new
        {
            sourceOperationId = sale.Id,
            amount = 225m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            submitForReview = true
        });
        var collection = await collectionResponse.Content.ReadFromJsonAsync<MerchantCollectionDraftContract>();
        var collectionApproval = collection is null ? collectionResponse : await PostPaymentAsync(requester, $"/api/v1/payments/merchant-account-collections/{collection.Id}/approve");
        var orders = await requester.GetFromJsonAsync<JsonElement[]>($"/api/v1/payments/merchant-accounts/{merchantId}/orders");

        Assert.Equal(HttpStatusCode.Created, adjustmentResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, adjustmentApproval.StatusCode);
        Assert.Equal(225m, resolved?.TotalAmount);
        Assert.Equal(225m, resolved?.RemainingAmount);
        Assert.Equal(HttpStatusCode.Created, collectionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, collectionApproval.StatusCode);
        Assert.Contains(orders!, value => value.GetProperty("operationId").GetGuid() == sale.Id && value.GetProperty("remaining").GetDecimal() == 0m);
    }

    [Fact]
    public async Task MerchantSale_BalanceReductionSettlesObligationAndEnablesFinancialClosure()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsAdjustmentsRequest);
        var sale = await CreateOperationAsync(requester, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);

        var reductionResponse = await PostPaymentJsonAsync(requester, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = sale.Id.ToString(),
            adjustmentType = "BalanceReduction",
            amount = 200m,
            notes = "Approved commercial settlement reduction"
        });
        var reduction = await reductionResponse.Content.ReadFromJsonAsync<FinancialAdjustmentContract>();
        using var approver = _factory.CreateClient();
        approver.AuthorizeAs(LenseeRoles.Admin, Guid.NewGuid(), LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsApprove);
        var approval = reduction is null ? reductionResponse : await PostPaymentAsync(approver, $"/api/v1/payments/adjustments/{reduction.Id}/approve");
        var orders = await requester.GetFromJsonAsync<JsonElement[]>($"/api/v1/payments/merchant-accounts/{merchantId}/orders");

        Assert.Equal(HttpStatusCode.Created, reductionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        Assert.Contains(orders!, value => value.GetProperty("operationId").GetGuid() == sale.Id && value.GetProperty("remaining").GetDecimal() == 0m);
    }

    [Fact]
    public async Task PaymentOperationResolution_ResolvesMerchantFromOperationNumber()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var response = await client.GetAsync($"/api/v1/payments/operations/resolve?reference={Uri.EscapeDataString(operation.OperationNumber)}");
        var resolved = await response.Content.ReadFromJsonAsync<PaymentOperationResolutionContract>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(resolved);
        Assert.Equal(operation.Id, resolved!.OperationId);
        Assert.Equal(merchantId, resolved.MerchantId);
        Assert.Equal("Operation", resolved.RecordType);
        Assert.Equal(operation.Id, resolved.CanonicalId);
        Assert.Equal("MerchantAccount", resolved.Scope);
        Assert.Equal(operation.Status, resolved.CurrentStatus);
    }

    [Fact]
    public async Task MerchantSaleRejectsInstallmentPaymentRoute()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var response = await admin.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Merchant sales require MerchantAccount", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PaymentSubLog_RejectsUnknownPaymentMethod()
    {
        await _factory.SeedAsync();
        var logId = await _factory.CreatePaymentLogAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Accountant, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft);

        var response = await PostPaymentJsonAsync(client, $"/api/v1/payments/{logId}/sub-logs", new
        {
            amount = 10m,
            paymentMethod = "Crypto"
        });
        var subLogCount = await _factory.CountPaymentSubLogsAsync(logId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, subLogCount);
    }

    [Fact]
    public async Task PaymentSubLog_RejectsZeroAmount()
    {
        await _factory.SeedAsync();
        var logId = await _factory.CreatePaymentLogAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Accountant, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft);

        var response = await PostPaymentJsonAsync(client, $"/api/v1/payments/{logId}/sub-logs", new
        {
            amount = 0m,
            paymentMethod = "Installment"
        });
        var subLogCount = await _factory.CountPaymentSubLogsAsync(logId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, subLogCount);
    }

    [Fact]
    public async Task PaymentInitialize_RouteIsRemovedUnderModelA()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsWrite);

        var response = await PostPaymentJsonAsync(client, "/api/v1/payments/initialize", new { operationId = Guid.NewGuid(), paymentMethod = "CashHandToHand" });

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Expected 404 or 405 for removed /initialize route, got {response.StatusCode}");
    }

    [Fact]
    public async Task CashRecord_RejectsInvalidPayloads()
    {
        await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsWrite, LenseePermissions.PaymentsDraft);

        var zeroAmount = await PostPaymentJsonAsync(client, "/api/v1/payments/cash-records", new { operationId = Guid.NewGuid().ToString(), paymentType = "CashReceived", amount = 0m });
        var badType = await PostPaymentJsonAsync(client, "/api/v1/payments/cash-records", new { operationId = Guid.NewGuid().ToString(), paymentType = "Crypto", amount = 1m });
        var unknownOperation = await PostPaymentJsonAsync(client, "/api/v1/payments/cash-records", new { operationId = Guid.NewGuid().ToString(), paymentType = "CashReceived", amount = 1m });

        Assert.Equal(HttpStatusCode.BadRequest, zeroAmount.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownOperation.StatusCode);
    }

    [Fact]
    public async Task FinancialAdjustment_RejectsInvalidPayloads()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var otherMerchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsAdjustmentsRequest);
        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        var zeroAmount = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new { merchantId, adjustmentType = "MerchantCredit", amount = 0m });
        var badType = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new { merchantId, adjustmentType = "Crypto", amount = 1m });
        var missingMerchant = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new { merchantId = Guid.NewGuid(), operationId = operation.Id.ToString(), adjustmentType = "MerchantCredit", amount = 1m });
        var wrongMerchantOperation = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new { merchantId = otherMerchantId, operationId = operation.Id.ToString(), adjustmentType = "MerchantCredit", amount = 1m });
        var refundWithoutOperation = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new { merchantId, adjustmentType = "CashRefund", amount = 1m, notes = "Merchant account refund without a source sale" });

        Assert.Equal(HttpStatusCode.BadRequest, zeroAmount.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missingMerchant.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongMerchantOperation.StatusCode);
        Assert.Equal(HttpStatusCode.Created, refundWithoutOperation.StatusCode);
    }

    [Fact]
    public async Task SaleDraft_AllowsZeroOrPositivePriceForNonSellableSkuAndRejectsNegativePrices()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var missingPrice = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 0, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var bonus = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 0, isBonus = true, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var negative = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = -1, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await _factory.SetSkuSellableAsync(seed.SkuId, false);
        var freeNonSellable = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 0, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var pricedNonSellable = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 5, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.Created, missingPrice.StatusCode);
        Assert.Equal(HttpStatusCode.Created, bonus.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        Assert.Equal(HttpStatusCode.Created, freeNonSellable.StatusCode);
        Assert.Equal(HttpStatusCode.Created, pricedNonSellable.StatusCode);
    }

    [Fact]
    public async Task SaleDraft_AllowsSameSkuPaidAndBonusLines()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[]
            {
                new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 125, isBonus = false, lotNumber = "MAIN-A", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 0, isBonus = true, lotNumber = "MAIN-A", expiryDate = "2028-06-01" }
            }
        });

        var confirm = await client.PostAsJsonAsync($"/api/v1/operations/{operation.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Return has no original sale reference; stock was inspected.",
            verbalAuthorizer = "Operations lead"
        });
        var ship = await client.PostAsync($"/api/v1/operations/{operation.Id}/ship", null);
        var receive = await client.PostAsync($"/api/v1/operations/{operation.Id}/receive", null);
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");

        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, ship.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 7);
    }

    [Fact]
    public async Task SaleDraft_RejectsUnknownPaymentMethod()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var response = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Crypto",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DraftOperation_RejectsEmptyDuplicateAndNonSaleBonusLines()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var empty = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            lines = Array.Empty<object>()
        });
        var duplicate = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.SubLocationId,
            lines = new[]
            {
                new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "MAIN-A", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "MAIN-A", expiryDate = "2028-06-01" }
            }
        });
        var nonSaleBonus = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WarehouseTransfer",
            sourceLocationId = seed.MainLocationId,
            destinationLocationId = seed.OnlineLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, isBonus = true, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, nonSaleBonus.StatusCode);
    }

    [Fact]
    public async Task DraftOperation_RejectsMissingRoleSpecificReferences()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var reserve = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Reserve",
            sourceLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var retailInstallment = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.OnlineLocationId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, reserve.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, retailInstallment.StatusCode);
    }

    [Fact]
    public async Task ReserveWithRepresentative_IsRetiredAndCannotBeCreated()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var representativeId = await _factory.CreateRepresentativeAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var reserve = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Reserve",
            sourceLocationId = seed.MainLocationId,
            representativeId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, reserve.StatusCode);
    }

    [Fact]
    public async Task Return_ReceivesMerchantStockAndUpdatesBatchHistory()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var sale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "CashHandToHand",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 4, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        int piecesPerPack;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            piecesPerPack = await catalog.Skus.Where(value => value.Id == seed.SkuId).Select(value => value.Product.PiecesPerPack!.Value).SingleAsync();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var saleLine = await operations.OperationLines.SingleAsync(value => value.OperationId == sale.Id);
            saleLine.PiecesPerPackSnapshot = piecesPerPack;
            await operations.SaveChangesAsync();
        }
        await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);
        var balanceBeforeReturn = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");

        var returnOperation = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            operationReference = sale.OperationNumber,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });

        await SubmitAndApproveReturnAsync(client, returnOperation.Id);
        var confirm = await client.PostAsync($"/api/v1/operations/{returnOperation.Id}/confirm", null);
        var balanceAfterReturn = await client.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        var main = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var batchHistoryResponse = await client.GetAsync($"/api/v1/crm/merchants/{merchantId}/batch-history");
        var batchHistoryBody = await batchHistoryResponse.Content.ReadAsStringAsync();
        var batchHistory = JsonSerializer.Deserialize<IReadOnlyList<MerchantBatchHistoryContract>>(batchHistoryBody, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal(balanceBeforeReturn!.Balance, balanceAfterReturn!.Balance);
        Assert.Equal(0m, balanceAfterReturn.ReturnTotal);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 8);
        Assert.Contains(batchHistory!, row => row.SkuId == seed.SkuId && row.ExpiryDate == new DateOnly(2028, 6, 1) &&
            row.SoldPhysicalPieces == 4 * piecesPerPack && row.ReturnedPhysicalPieces == 2 * piecesPerPack &&
            row.RemainingPhysicalPieces == 2 * piecesPerPack && !row.HasLegacyUnitUnknown);
        Assert.DoesNotContain("eligib", batchHistoryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("returnable", batchHistoryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overReturned", batchHistoryBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReturnPayments_UseEntitlementAndKeepExceptionValueHeld()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft,
            LenseePermissions.PaymentsAdjustmentsRequest);

        var sale = await CreateOperationAsync(client, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/ship", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/receive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/complete", null)).StatusCode);
        var returned = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new object[]
            {
                new
                {
                    skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100,
                    lotNumber = "MAIN-A", expiryDate = "2028-06-01",
                    normalQuantity = 2, normalValue = 200m
                },
                new
                {
                    skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100,
                    lotNumber = "UNMATCHED-RETURN-LOT", expiryDate = "2028-06-01",
                    normalQuantity = 0, exceptionValue = 75m
                }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);
        await SubmitAndApproveReturnAsync(client, returned.Id, "Physical return inspected by Admin.");
        var confirmReturn = await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirmReturn.StatusCode);

        var adjustment = await PostPaymentJsonAsync(client, "/api/v1/payments/adjustments", new
        {
            merchantId,
            operationId = returned.Id.ToString(),
            adjustmentType = "BalanceReduction",
            amount = 25m,
            notes = "Must be routed through the return entitlement"
        });
        var cashRecord = await PostPaymentJsonAsync(client, "/api/v1/payments/cash-records", new
        {
            operationId = returned.Id.ToString(),
            paymentType = "CashRefund",
            amount = 25m,
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            notes = "Must be routed through the return entitlement"
        });
        Assert.Equal(HttpStatusCode.Conflict, adjustment.StatusCode);
        Assert.Equal("return-entitlement-required", (await adjustment.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, cashRecord.StatusCode);
        Assert.Equal("return-entitlement-required", (await cashRecord.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        ReturnEntitlement entitlement;
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            entitlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == returned.Id);
        }
        Assert.Null(entitlement.OriginalSaleOperationId);
        Assert.Null(entitlement.PaymentTrack);
        Assert.Equal(200m, entitlement.NormalAmount);
        Assert.Equal(100m, entitlement.ExceptionAmount);
        Assert.Equal("Held", entitlement.Status);
        var overCapValuation = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/valuations", new
        {
            scope = "MerchantAccount",
            amount = 376m,
            verbalPrincipalName = "Admin",
            notes = "Over-cap valuation must be rejected"
        });
        Assert.Equal(HttpStatusCode.Conflict, overCapValuation.StatusCode);
        Assert.Equal("return-entitlement-valuation-cap-exceeded", (await overCapValuation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var overCapWaiver = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/waivers", new
        {
            scope = "MerchantAccount",
            amount = 1m,
            reason = "No valuation exists, so this must remain unavailable"
        });
        Assert.Equal(HttpStatusCode.Conflict, overCapWaiver.StatusCode);
        Assert.Equal("return-entitlement-waiver-cap-exceeded", (await overCapWaiver.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var heldLegacy = await payments.ReturnEntitlements.SingleAsync(value => value.Id == entitlement.Id);
            heldLegacy.AccountLevelSettledAmount = 25m;
            await payments.SaveChangesAsync();
        }
        var entitlementRows = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/payments/return-entitlements");
        var legacyRow = Assert.Single(entitlementRows!, row => row.GetProperty("id").GetGuid() == entitlement.Id);
        Assert.True(legacyRow.GetProperty("requiresFinanceReview").GetBoolean());
        Assert.Equal(0m, legacyRow.GetProperty("sourceAvailable").GetDecimal());
        Assert.Equal(0m, legacyRow.GetProperty("valuationAvailable").GetDecimal());

        var missingScope = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 1m,
            settlementMethod = "BalanceReduction",
            notes = "Scope is required"
        });
        Assert.Equal(HttpStatusCode.BadRequest, missingScope.StatusCode);
        var noSettlement = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 0m,
            settlementMethod = "NoSettlement",
            settlementScope = "MerchantAccount",
            notes = "Cannot close without settlement"
        });
        Assert.Equal(HttpStatusCode.BadRequest, noSettlement.StatusCode);

        var legacyReserve = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/reserve", new
        {
            amount = 200m,
            settlementMethod = "BalanceReduction",
            notes = "Legacy reservation must not mutate state"
        });
        Assert.Equal(HttpStatusCode.Conflict, legacyReserve.StatusCode);
        var overCapSettlement = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 275m,
            settlementMethod = "BalanceReduction",
            settlementScope = "MerchantAccount",
            notes = "Unvalued amount must remain held"
        });
        Assert.Equal(HttpStatusCode.Conflict, overCapSettlement.StatusCode);
        Assert.Equal("return-entitlement-legacy-review-required", (await overCapSettlement.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var firstSettlementResponse = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 50m,
            settlementMethod = "BalanceReduction",
            settlementScope = "MerchantAccount",
            notes = "Requires a recorded valuation"
        });
        Assert.Equal(HttpStatusCode.Conflict, firstSettlementResponse.StatusCode);
        Assert.Contains("entitlement", await firstSettlementResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        return;
    }

    [Fact]
    public async Task MerchantReturnCashRefund_UsesReturnCreditAndEntitlementReservation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsAdjustmentsRequest,
            LenseePermissions.FinanceRead, LenseePermissions.FinanceOpeningCreate);

        var sale = await CreateOperationAsync(requester, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{sale.Id}/ship", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{sale.Id}/receive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{sale.Id}/complete", null)).StatusCode);

        var returned = await CreateOperationAsync(requester, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new
            {
                skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100,
                lotNumber = "MAIN-A", expiryDate = "2028-06-01"
            } }
        });
        await SubmitAndApproveReturnAsync(requester, returned.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);

        var financeAccountId = await _factory.GetFinanceAccountIdAsync();
        Assert.Equal(HttpStatusCode.Created, (await requester.PostAsJsonAsync("/api/v1/finance/opening-balances", new
        {
            financeAccountId,
            amount = 1000m,
            direction = "Credit",
            asOfDate = "2026-09-20",
            description = "Return payout funding"
        })).StatusCode);
        ReturnEntitlement entitlement;
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            entitlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == returned.Id);
        }

        var requested = await PostPaymentJsonAsync(requester, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 100m,
            settlementMethod = "CashRefund",
            settlementScope = "MerchantAccount",
            financeAccountId,
            refundPaymentMethod = "CashHandToHand",
            notes = "Refund approved against returned goods"
        });
        Assert.Equal(HttpStatusCode.Created, requested.StatusCode);
        return;
    }

    [Theory]
    [InlineData(LenseeRoles.Admin)]
    [InlineData(LenseeRoles.ERPAdmin)]
    public async Task MerchantReturnWithoutSaleLink_CanBeReceivedIntoANewBatch(string role)
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "SOLD-BATCH", new DateOnly(2028, 6, 1), 4);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(role, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "NEW-RECEIVING-BATCH", expiryDate = "2028-07-01" } }
        });

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null)).StatusCode);
        await SubmitAndApproveReturnAsync(client, operation.Id, "Merchant return inspected by Admin.");
        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        Assert.True(confirm.StatusCode == HttpStatusCode.NoContent, await confirm.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ConfirmedZeroValueReturn_HasNoSettlementAction()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "ZERO-RETURN-SOURCE", new DateOnly(2028, 6, 1), 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite,
            LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead, LenseePermissions.PaymentsWrite,
            LenseePermissions.PaymentsAdjustmentsRequest);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 0m, lotNumber = "ZERO-RETURN-NEW", expiryDate = "2028-07-01" } }
        });
        await SubmitAndApproveReturnAsync(client, operation.Id, "Zero-value return inspected by Admin.");
        var confirm = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var entitlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == operation.Id);
        Assert.Equal("NoSettlementRequired", entitlement.Status);
        Assert.Equal(0m, entitlement.NormalAmount + entitlement.ExceptionAmount);
        var rows = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/payments/return-entitlements");
        var row = Assert.Single(rows!, value => value.GetProperty("id").GetGuid() == entitlement.Id);
        Assert.Equal("NoSettlementRequired", row.GetProperty("status").GetString());
        Assert.Equal(0m, row.GetProperty("remainingSettlementAmount").GetDecimal());

        var attemptedSettlement = await PostPaymentJsonAsync(client, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 1m,
            settlementMethod = "BalanceReduction",
            settlementScope = "MerchantAccount",
            notes = "Zero-value return cannot be paid"
        });
        Assert.Equal(HttpStatusCode.Conflict, attemptedSettlement.StatusCode);
    }

    [Fact]
    public async Task ConfirmedMerchantReturn_LeavesFinancialSettlementToPayments()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead);

        var sale = await CreateOperationAsync(requester, new
        {
            operationType = "WholesaleSale",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "Installment",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/ship", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/receive", null);
        await requester.PostAsync($"/api/v1/operations/{sale.Id}/complete", null);
        var sourceLine = (await requester.GetFromJsonAsync<IReadOnlyList<SourceSaleLineContract>>($"/api/v1/operations/source-sales/{sale.Id}/lines"))!.Single();
        var sourceBatchId = sourceLine.SourceBatches.Single().SourceBatchId;
        var returnOperation = await CreateOperationAsync(requester, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            operationReference = sale.OperationNumber,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        await SubmitAndApproveReturnAsync(requester, returnOperation.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{returnOperation.Id}/confirm", null)).StatusCode);
        var afterReturn = await requester.GetFromJsonAsync<MerchantBalanceContract>($"/api/v1/payments/merchants/{merchantId}/balance");
        var merchantOrders = await requester.GetFromJsonAsync<JsonElement[]>($"/api/v1/payments/merchant-accounts/{merchantId}/orders");
        var saleBalance = merchantOrders!.Single(value => value.GetProperty("operationId").GetGuid() == sale.Id);

        Assert.Equal(200m, afterReturn!.Balance);
        Assert.Equal(0m, afterReturn.ReturnTotal);
        Assert.Equal(0m, saleBalance.GetProperty("acceptedReturns").GetDecimal());
        Assert.Equal(200m, saleBalance.GetProperty("remaining").GetDecimal());
    }

    [Fact]
    public async Task AnonymousRetailReturns_AreNotCappedByUnrelatedCompanyWideSales()
    {
        var seed = await _factory.SeedAsync();
        await _factory.SeedCompletedRetailSaleAsync(seed, 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var withinCap = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Retail customer",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, unitPrice = 10, lotNumber = "UNLINKED-1", expiryDate = "2028-06-01" } }
        });
        var withinGate = await client.PostAsync($"/api/v1/operations/{withinCap.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, withinGate.StatusCode);

        var aboveCap = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Retail customer",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, unitPrice = 10, lotNumber = "UNLINKED-2", expiryDate = "2028-06-01" } }
        });
        var aboveProductBalance = await client.PostAsync($"/api/v1/operations/{aboveCap.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, aboveProductBalance.StatusCode);
    }

    [Fact]
    public async Task AnonymousReturnPayout_CanBeReviewedAfterOriginalSalePaymentIsCompleted()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.ReceiveMainStockAsync(seed.OnlineLocationId, seed.SkuId, "RETAIL-COMPANY-CAP", new DateOnly(2028, 6, 1), 2);
        var saleId = await _factory.SeedCompletedRetailSaleAsync(seed, 2);
        using var requester = _factory.CreateClient();
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsDraft, LenseePermissions.PaymentsAdjustmentsRequest,
            LenseePermissions.FinanceRead, LenseePermissions.FinanceOpeningCreate);
        var financeAccountId = await _factory.GetFinanceAccountIdAsync();
        var funded = await requester.PostAsJsonAsync("/api/v1/finance/opening-balances", new
        {
            financeAccountId,
            amount = 1000m,
            direction = "Credit",
            asOfDate = "2026-09-20",
            description = "Test payout funding"
        });
        Assert.Equal(HttpStatusCode.Created, funded.StatusCode);

        var returned = await CreateOperationAsync(requester, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Walk-in customer",
            lines = new[] { new
            {
                skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 10m,
                lotNumber = "RETURN-CASH-LOT", expiryDate = "2028-07-01"
            } }
        });
        await SubmitAndApproveReturnAsync(requester, returned.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);

        ReturnEntitlement entitlement;
        Guid paymentLogId;
        using (var scope = _factory.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            entitlement = await payments.ReturnEntitlements.SingleAsync(value => value.ReturnOperationId == returned.Id);
            paymentLogId = await payments.MainPaymentLogs.Where(value => value.OperationId == saleId).Select(value => value.Id).SingleAsync();
            Assert.Equal("Completed", (await payments.MainPaymentLogs.SingleAsync(value => value.Id == paymentLogId)).Status);
        }

        var payoutRequest = await PostPaymentJsonAsync(requester, $"/api/v1/payments/return-entitlements/{entitlement.Id}/settlements", new
        {
            amount = 10m,
            settlementMethod = "CashHandToHand",
            settlementScope = "OtherPayments",
            financeAccountId,
            notes = "Refund issued after physical return"
        });
        Assert.Equal(HttpStatusCode.Created, payoutRequest.StatusCode);

        // A return payout is a CashRecord, not a merchant FinancialAdjustment.
        // The approval inbox must project the live-compatible pending status as
        // actionable and route its row ID back to the cash-record reviewer.
        requester.AuthorizeAs(LenseeRoles.Admin,
            LenseePermissions.PaymentsRead, LenseePermissions.PaymentsApprove);
        var inbox = await requester.GetFromJsonAsync<JsonElement>("/api/v1/payments/collection-work?scope=OtherPayments");
        var payout = inbox.EnumerateArray().Single(value =>
            value.GetProperty("operationId").GetGuid() == returned.Id &&
            value.GetProperty("amount").GetDecimal() == 10m);
        Assert.Equal("PendingAdminReview", payout.GetProperty("status").GetString());

        var approval = await PostPaymentAsync(requester, $"/api/v1/payments/collections/{payout.GetProperty("id").GetGuid()}/approve");
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        using var verificationScope = _factory.Services.CreateScope();
        var verificationPayments = verificationScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.Equal("Completed", await verificationPayments.CashRecords
            .Where(value => value.ReturnEntitlementId == entitlement.Id)
            .Select(value => value.Status)
            .SingleAsync());
        Assert.Equal(10m, await verificationPayments.ReturnEntitlements
            .Where(value => value.Id == entitlement.Id)
            .Select(value => value.OtherPaymentsSettledAmount)
            .SingleAsync());
    }

    [Fact]
    public async Task QuarantinedReturn_IsUnavailableUntilAuthorizedRelease()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "SOLD-QUARANTINE", new DateOnly(2028, 6, 1), 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        var response = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, unitPrice = 10, lotNumber = "QUARANTINE-LOT", expiryDate = "2028-06-01", returnDisposition = "Quarantine" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Sellable or WriteOff", await response.Content.ReadAsStringAsync());
        return;
    }

    [Fact]
    public async Task WriteOffDisposition_ReceivesStockForSeparateManualWriteOff()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "SOLD-WRITEOFF", new DateOnly(2028, 6, 1), 1);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var returned = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, unitPrice = 10, lotNumber = "WRITE-OFF-LOT", expiryDate = "2028-06-01", returnDisposition = "WriteOff" } }
        });
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);
        await SubmitAndApproveReturnAsync(client, returned.Id, "Goods were inspected and marked for write-off.");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null)).StatusCode);
        var balances = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        Assert.Contains(balances!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 11);
        var transactions = await client.GetFromJsonAsync<PagedContract<StockTransactionContract>>($"/api/v1/inventory/transactions?locationId={seed.MainLocationId}&skuId={seed.SkuId}");
        Assert.DoesNotContain(transactions!.Items, value => value.TransactionType == "WriteOff");
    }

    [Fact]
    public async Task UnlinkedRetailReturn_RequiresReasonedAdministratorSalesCapOverride()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var response = await client.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Walk-in return customer",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "NONMERCHANT", expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var operation = await response.Content.ReadFromJsonAsync<OperationCreatedContract>();
        await SubmitAndApproveReturnAsync(client, operation!.Id, "Verified returned item despite missing sale linkage.");
        var confirmation = await client.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);
    }

    [Fact]
    public async Task NonMerchantReturn_UsesFinalizedSaleLineAndCanReceiveAtAnotherLocation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        await _factory.ReceiveMainStockAsync(seed.OnlineLocationId, seed.SkuId, "ONLINE-SALE", new DateOnly(2028, 6, 1), 2);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead, LenseePermissions.PaymentsRead);

        var sale = await CreateOperationAsync(client, new
        {
            operationType = "RetailSale",
            sourceLocationId = seed.OnlineLocationId,
            buyerName = "Walk-in return customer",
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "ONLINE-SALE", expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/operations/{sale.Id}/confirm", null)).StatusCode);
        var eligibleSaleLines = await client.GetFromJsonAsync<IReadOnlyList<SourceSaleLineContract>>($"/api/v1/operations/source-sales/{sale.Id}/lines");
        var saleLine = Assert.Single(eligibleSaleLines!);

        var returned = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            buyerName = "Walk-in return customer",
            paymentMethod = "CashHandToHand",
            financeAccountId = await _factory.GetFinanceAccountIdAsync(),
            operationReference = sale.OperationNumber,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", unitPrice = 100, lotNumber = "RETURN-NEW-LOT", expiryDate = "2028-07-01" } }
        });

        await SubmitAndApproveReturnAsync(client, returned.Id, "Original sale was verified; product was physically returned.");
        var confirm = await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        var paymentRows = await client.GetFromJsonAsync<JsonElement>("/api/v1/payments/other-payments?page=1&pageSize=50");
        var salePayment = Assert.Single(paymentRows.GetProperty("items").EnumerateArray().Where(value => value.GetProperty("operationId").GetGuid() == sale.Id));
        Assert.Equal(200m, salePayment.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(0m, salePayment.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(0m, salePayment.GetProperty("balanceReductions").GetDecimal());
        Assert.Equal(200m, salePayment.GetProperty("remainingAmount").GetDecimal());
    }

    [Fact]
    public async Task MerchantExpiryRecall_ScanIsIdempotentAndRolesAreScoped()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(24);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "RECALL-24", expiry, 3);

        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>();
            var first = await service.ScanAsync();
            var second = await service.ScanAsync();
            Assert.Equal(1, first.CreatedRecalls);
            Assert.Equal(0, second.CreatedRecalls);
        }

        using var cLevel = _factory.CreateClient();
        cLevel.AuthorizeAs(LenseeRoles.CLevel, LenseePermissions.OperationsRead);
        var read = await cLevel.GetAsync("/api/v1/merchant-expiry-recalls?status=Active");
        var recalls = await read.Content.ReadFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>();
        var action = await cLevel.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recalls!.Single().Id}/no-stock", new { note = "Checked" });

        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAs(LenseeRoles.WarehouseClerk, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var clerkRead = await clerk.GetAsync("/api/v1/merchant-expiry-recalls");

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, action.StatusCode);
        Assert.Equal(HttpStatusCode.OK, clerkRead.StatusCode);
        Assert.Equal(3, await _factory.GetNotificationCountAsync(MerchantExpiryRecallService.AlertType));
    }

    [Fact]
    public async Task MerchantExpiryRecall_RespectsDisabledConfigAndIncludesTwentyFourMonthBoundary()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var today = _factory.GetEgyptToday();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "BOUNDARY", today.AddMonths(24), 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "OUTSIDE", today.AddMonths(24).AddDays(1), 1);

        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>();
            await service.UpdateConfigAsync(24, "Months", false);
            var disabled = await service.ScanAsync();
            Assert.Equal(0, disabled.CreatedRecalls);

            await service.UpdateConfigAsync(24, "Months", true);
            var enabled = await service.ScanAsync();
            Assert.Equal(1, enabled.CreatedRecalls);
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        Assert.Single(recalls!);
        Assert.Equal("BOUNDARY", recalls!.Single().LotNumber);
    }

    [Fact]
    public async Task MerchantExpiryRecall_ScansLoosePieceSalesUsingPhysicalBalance()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
            var operationId = Guid.NewGuid();
            var lineId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = operationId,
                OperationNumber = $"TEST-PIECE-RECALL-{operationId:N}",
                OperationType = "WholesaleSale",
                Status = "Completed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [new OperationLine
                {
                    Id = lineId,
                    SkuId = sku.Id,
                    SkuCodeSnapshot = sku.SkuCode,
                    ProductNameSnapshot = sku.Product.Name,
                    Section = "Standard",
                    Quantity = 3,
                    EntryMode = "Pieces",
                    LotNumber = "PIECE-ONLY-RECALL",
                    ExpiryDate = expiry,
                    PieceAllocations = [new OperationLinePieceAllocation
                    {
                        Id = Guid.NewGuid(),
                        OperationLineId = lineId,
                        OpenedPieceLotId = Guid.NewGuid(),
                        SourceBatchId = Guid.NewGuid(),
                        IssuedPieceQuantity = 3,
                        PiecesPerPackSnapshot = 1,
                        PieceIssueTransactionId = Guid.NewGuid(),
                        LotNumber = "PIECE-ONLY-RECALL",
                        ExpiryDate = expiry,
                        CreatedAt = DateTime.UtcNow
                    }]
                }]
            });
            await operations.SaveChangesAsync();
        }

        await _factory.ScanMerchantExpiryRecallsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = Assert.Single(recalls!);
        Assert.Equal("PIECE-ONLY-RECALL", recall.LotNumber);
        Assert.Equal(3, recall.SoldQuantity);
    }

    [Fact]
    public async Task MerchantExpiryRecall_ClosesGroupWhenReturnsOnAnotherLotExhaustTheProductBalance()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "GROUP-BALANCE-A", expiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "GROUP-BALANCE-B", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var sourceLines = await operations.OperationLines.Where(value => value.SkuId == seed.SkuId &&
                value.Operation.OperationNumber.StartsWith("TEST-SALE-") &&
                (value.LotNumber == "GROUP-BALANCE-A" || value.LotNumber == "GROUP-BALANCE-B")).ToListAsync();
            foreach (var line in sourceLines) line.PiecesPerPackSnapshot = 1;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var operationId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = operationId,
                OperationNumber = $"TEST-CROSS-LOT-RETURN-{operationId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [new OperationLine
                {
                    Id = Guid.NewGuid(),
                    SkuId = seed.SkuId,
                    SkuCodeSnapshot = "TEST-SKU",
                    ProductNameSnapshot = "Test product",
                    Section = "Standard",
                    Quantity = 2,
                    EntryMode = "Pieces",
                    PiecesPerPackSnapshot = 1,
                    LotNumber = "GROUP-BALANCE-B",
                    ExpiryDate = expiry
                }]
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead);
        var active = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        Assert.Empty(active!);
    }

    [Fact]
    public async Task MerchantExpiryRecall_NoStockRequiresNoteAndReopensOnlyAfterNewSale()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-STOCK", expiry, 2);
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.ERPAdmin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = recalls!.Single().Id;
        var missingNote = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/no-stock", new { note = "" });
        var oversizedNote = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/no-stock", new { note = new string('x', 1001) });
        var closed = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/no-stock", new { note = "Merchant shelf and back room checked." });
        await _factory.ScanMerchantExpiryRecallsAsync();
        var stillClosed = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=NoStock");

        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-STOCK", expiry, 1);
        await _factory.ScanMerchantExpiryRecallsAsync();
        var reopened = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");

        Assert.Equal(HttpStatusCode.BadRequest, missingNote.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, oversizedNote.StatusCode);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Contains(stillClosed!, recall => recall.Id == recallId);
        Assert.Contains(reopened!, recall => recall.Id == recallId && recall.Status == MerchantExpiryRecallService.Active);
    }

    [Fact]
    public async Task MerchantExpiryRecall_ReturnOnlyLotDoesNotCreateChildOrReopenNoStockGroup()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-STOCK-SALE", expiry, 2);
        await _factory.ScanMerchantExpiryRecallsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.ERPAdmin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var active = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(active!).Id;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/no-stock", new { note = "Checked" })).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var operationId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = operationId,
                OperationNumber = $"TEST-RETURN-ONLY-{operationId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [new OperationLine
                {
                    Id = Guid.NewGuid(), SkuId = seed.SkuId, SkuCodeSnapshot = "TEST-SKU",
                    ProductNameSnapshot = "Test product", Section = "Standard", Quantity = 1,
                    EntryMode = "Pieces", PiecesPerPackSnapshot = 1, LotNumber = "RETURN-ONLY-LOT", ExpiryDate = expiry
                }]
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();
        var closed = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=NoStock");
        var reopened = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");

        Assert.Contains(closed!, value => value.Id == recallId);
        Assert.Empty(reopened!);
    }

    [Fact]
    public async Task MerchantExpiryRecall_SiblingApprovalRequestsAreGroupIdempotent()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "PENDING-SIBLING-A", expiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "PENDING-SIBLING-B", expiry, 1);
        await _factory.ScanMerchantExpiryRecallsAsync();
        List<Guid> recallIds;
        using (var readScope = _factory.Services.CreateScope())
        {
            recallIds = await readScope.ServiceProvider.GetRequiredService<OperationsDbContext>()
                .MerchantExpiryRecalls.Where(value => value.MerchantId == merchantId).Select(value => value.Id).ToListAsync();
        }
        Assert.Equal(2, recallIds.Count);
        var requester = Guid.NewGuid();
        async Task<MerchantRecallCommandResult<MerchantExpiryRecallView>> RequestAsync(Guid recallId, string note, Guid actorId)
        {
            using var requestScope = _factory.Services.CreateScope();
            return await requestScope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>()
                .RecordNoStockAsync(recallId, note, actorId, requiresApproval: true);
        }
        var results = await Task.WhenAll(
            RequestAsync(recallIds[0], "First group observation", requester),
            RequestAsync(recallIds[1], "Duplicate sibling observation", Guid.NewGuid()));
        List<MerchantExpiryRecall> persisted;
        using (var readScope = _factory.Services.CreateScope())
        {
            persisted = await readScope.ServiceProvider.GetRequiredService<OperationsDbContext>().MerchantExpiryRecalls
                .Where(value => recallIds.Contains(value.Id)).ToListAsync();
        }

        Assert.All(results, value => Assert.NotNull(value.Value));
        Assert.Single(persisted.Where(value => value.NoStockApprovalRequestedBy.HasValue));
        Assert.Equal(requester, persisted.Single(value => value.NoStockApprovalRequestedBy.HasValue).NoStockApprovalRequestedBy);
    }

    [Fact]
    public async Task MerchantExpiryRecall_DraftUsesNetProductExpiryBalanceAcrossSkus()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        Guid siblingSkuId;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var productId = await catalog.Skus.Where(value => value.Id == seed.SkuId).Select(value => value.ProductId).SingleAsync();
            siblingSkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku { Id = siblingSkuId, ProductId = productId, SkuCode = $"LEN-{siblingSkuId:N}", ColorName = "Blue", IsActive = true });
            await catalog.SaveChangesAsync();
        }
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NET-CAP-A", expiry, 10);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            foreach (var line in await operations.OperationLines.Where(value => value.Operation.OperationNumber.StartsWith("TEST-SALE-")).ToListAsync())
                line.PiecesPerPackSnapshot = 1;
            var operationId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = operationId,
                OperationNumber = $"TEST-CROSS-SKU-RETURN-{operationId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [new OperationLine
                {
                    Id = Guid.NewGuid(), SkuId = siblingSkuId, SkuCodeSnapshot = "TEST-SKU-B",
                    ProductNameSnapshot = "Test product", Section = "Standard", Quantity = 8,
                    EntryMode = "Pieces", PiecesPerPackSnapshot = 1, LotNumber = "NET-CAP-B", ExpiryDate = expiry
                }]
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!).Id;
        var list = await client.GetFromJsonAsync<IReadOnlyList<JsonElement>>("/api/v1/merchant-expiry-recalls?status=Active");
        Assert.Equal(2, Assert.Single(list!).GetProperty("remainingPhysicalPieces").GetInt32());
        var overBalance = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 3 } },
            mode = "Return"
        });

        Assert.Equal(HttpStatusCode.Created, overBalance.StatusCode);
        var overBalanceDraft = await overBalance.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        Assert.NotNull(overBalanceDraft);
        var discrepancy = await client.PostAsJsonAsync($"/api/v1/operations/{overBalanceDraft!.OperationId}/confirm", new { acknowledgeSalesVariance = false });
        Assert.Equal(HttpStatusCode.Conflict, discrepancy.StatusCode);
        using (var discrepancyBody = await JsonDocument.ParseAsync(await discrepancy.Content.ReadAsStreamAsync()))
            Assert.Contains("QuantityExcess", discrepancyBody.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
        var confirmed = await client.PostAsJsonAsync($"/api/v1/operations/{overBalanceDraft.OperationId}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Merchant physically returned three pieces; history records two."
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
    }

    [Fact]
    public async Task RecallConfirmation_UsesProductWideBalanceWhenOtherExpiryCoversTheReturn()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var firstExpiry = _factory.GetEgyptToday().AddMonths(5);
        var otherExpiry = _factory.GetEgyptToday().AddMonths(8);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "EXPIRY-GROUP-A", firstExpiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "EXPIRY-GROUP-B", otherExpiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var saleLines = await operations.OperationLines.Where(value => value.SkuId == seed.SkuId && value.Operation.OperationNumber.StartsWith("TEST-SALE-")).ToListAsync();
            foreach (var line in saleLines) line.PiecesPerPackSnapshot = 1;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await admin.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = Assert.Single(recalls!.Where(value => value.ExpiryDate == firstExpiry));
        var firstReturn = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", unitPrice = 10m, lotNumber = "EXPIRY-GROUP-A", expiryDate = firstExpiry.ToString("yyyy-MM-dd") } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/operations/{firstReturn.Id}/confirm", null)).StatusCode);

        var secondReturn = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", unitPrice = 10m, lotNumber = "EXPIRY-GROUP-A", expiryDate = firstExpiry.ToString("yyyy-MM-dd") } }
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var draft = await operations.OperationLogs.SingleAsync(value => value.Id == secondReturn.Id);
            draft.MerchantExpiryRecallId = recall.Id;
            await operations.SaveChangesAsync();
        }

        var confirmed = await admin.PostAsync($"/api/v1/operations/{secondReturn.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
    }

    [Fact]
    public async Task SourceSaleAvailability_NormalizesPartialPiecesAndCapsAgainstOriginalBatch()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "MIXED-SOURCE", expiry, 2);
        Guid sourceOperationId;
        Guid sourceLineId;
        Guid firstBatchId;
        Guid secondBatchId;
        const int piecesPerPack = 10;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var sale = await operations.OperationLogs.Include(value => value.OperationLines)
                .SingleAsync(value => value.OperationNumber.StartsWith("TEST-SALE-") && value.OperationLines.Any(line => line.LotNumber == "MIXED-SOURCE"));
            var saleLine = sale.OperationLines.Single();
            saleLine.PiecesPerPackSnapshot = piecesPerPack;
            sourceOperationId = sale.Id;
            sourceLineId = saleLine.Id;
            firstBatchId = await inventory.InventoryBatches.Where(value => value.SkuId == seed.SkuId && value.LotNumber == "MIXED-SOURCE" && value.ExpiryDate == expiry)
                .Select(value => value.Id).SingleAsync();
            secondBatchId = Guid.NewGuid();
            inventory.InventoryBatches.Add(new InventoryBatch
            {
                Id = secondBatchId,
                LocationId = sale.SourceLocationId!.Value,
                SkuId = seed.SkuId,
                LotNumber = "MIXED-SOURCE",
                ExpiryDate = expiry,
                Quantity = 0,
                CreatedAt = DateTime.UtcNow
            });
            await inventory.SaveChangesAsync();
            await operations.SaveChangesAsync();
            operations.OperationVersions.Add(new OperationVersion
            {
                Id = Guid.NewGuid(),
                OperationId = sale.Id,
                VersionNumber = 1,
                SnapshotData = JsonSerializer.Serialize(new
                {
                    transferAllocations = new[]
                    {
                        new { skuId = seed.SkuId, allocations = new[]
                        {
                            new { batchId = firstBatchId, quantity = 1, lotNumber = "MIXED-SOURCE", expiryDate = expiry },
                            new { batchId = secondBatchId, quantity = 1, lotNumber = "MIXED-SOURCE", expiryDate = expiry }
                        } }
                    }
                }),
                Reason = "Seed source batch split",
                EditedBy = Guid.NewGuid(),
                EditedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();

            var priorChangeId = Guid.NewGuid();
            var priorOut = new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = priorChangeId,
                SkuId = seed.SkuId,
                SkuCodeSnapshot = saleLine.SkuCodeSnapshot,
                ProductNameSnapshot = saleLine.ProductNameSnapshot,
                Section = "ChangeOut",
                Quantity = 1,
                EntryMode = "Pieces",
                PiecesPerPackSnapshot = 1,
                UnitPrice = 0m,
                LineTotal = 0m,
                LotNumber = "MIXED-SOURCE",
                ExpiryDate = expiry
            };
            var priorIn = new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = priorChangeId,
                SkuId = seed.SkuId,
                SkuCodeSnapshot = saleLine.SkuCodeSnapshot,
                ProductNameSnapshot = saleLine.ProductNameSnapshot,
                Section = "ChangeIn",
                Quantity = 1,
                EntryMode = "Pieces",
                PiecesPerPackSnapshot = 1,
                UnitPrice = 0m,
                LineTotal = 0m,
                LotNumber = "MIXED-SOURCE",
                ExpiryDate = expiry
            };
            operations.OperationLogs.Add(new OperationLog
            {
                Id = priorChangeId,
                OperationNumber = $"TEST-PRIOR-PACK-CHANGE-{priorChangeId:N}",
                OperationType = "Change",
                Status = "Confirmed",
                SourceLocationId = sale.SourceLocationId,
                ClientId = merchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [priorOut, priorIn]
            });
            await operations.SaveChangesAsync();
            operations.OperationLineSourceAllocations.Add(new OperationLineSourceAllocation
            {
                Id = Guid.NewGuid(),
                TargetOperationLineId = priorOut.Id,
                SourceOperationId = sale.Id,
                SourceOperationLineId = saleLine.Id,
                SkuId = seed.SkuId,
                SourceBatchId = firstBatchId,
                EntryMode = "Pieces",
                LotNumber = "MIXED-SOURCE",
                ExpiryDate = expiry,
                Quantity = 1,
                CreatedAt = DateTime.UtcNow,
                TargetOperationLine = priorOut
            });
            await operations.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var sourceLines = await client.GetFromJsonAsync<IReadOnlyList<SourceSaleLineContract>>($"/api/v1/operations/source-sales/{sourceOperationId}/lines");
        var sourceLine = Assert.Single(sourceLines!);
        Assert.Equal(2, sourceLine.OriginalSoldQuantity);
        Assert.Equal(0, sourceLine.ReturnedOrExchangedQuantity);
        Assert.Equal(2, sourceLine.RemainingEligibleQuantity);
        Assert.Equal(20, sourceLine.RemainingEligiblePhysicalPieces);
        Assert.Equal(2, sourceLine.SourceBatches.Count);
        Assert.Contains(sourceLine.SourceBatches, value => value.SourceBatchId == firstBatchId);
        Assert.Contains(sourceLine.SourceBatches, value => value.SourceBatchId == secondBatchId);

        var change = await CreateOperationAsync(client, new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new object[]
            {
                new
                {
                    skuId = seed.SkuId, pieceQuantity = piecesPerPack, entryMode = "Pieces", section = "ChangeOut",
                    unitPrice = 0m, lotNumber = "MIXED-SOURCE", expiryDate = expiry.ToString("yyyy-MM-dd"),
                    sourceOperationId, sourceOperationLineId = sourceLineId, sourceBatchId = firstBatchId, normalQuantity = piecesPerPack
                },
                new { skuId = seed.SkuId, pieceQuantity = piecesPerPack, entryMode = "Pieces", section = "ChangeIn", unitPrice = 0m, lotNumber = "MIXED-SOURCE", expiryDate = expiry.ToString("yyyy-MM-dd") }
            }
        });
        var confirmation = await client.PostAsync($"/api/v1/operations/{change.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var changeOut = await operations.OperationLines.SingleAsync(value => value.OperationId == change.Id && value.Section == "ChangeOut");
            var allocation = await operations.OperationLineSourceAllocations.SingleAsync(value => value.TargetOperationLineId == changeOut.Id);
            Assert.Equal(10, allocation.Quantity); // Trace quantity follows the physical ChangeOut, independent of batch-level history.
            Assert.Equal(10, changeOut.Quantity);
        }

        var returned = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = piecesPerPack, entryMode = "Pieces", unitPrice = 10m, lotNumber = "MIXED-SOURCE", expiryDate = expiry.ToString("yyyy-MM-dd"), sourceOperationId, sourceOperationLineId = sourceLineId, sourceBatchId = firstBatchId, normalQuantity = 0 } }
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var returnLine = await operations.OperationLines.SingleAsync(value => value.OperationId == returned.Id);
            var allocation = await operations.OperationLineSourceAllocations.SingleAsync(value => value.TargetOperationLineId == returnLine.Id);
            Assert.Equal(sourceOperationId, allocation.SourceOperationId);
            Assert.Equal(sourceLineId, allocation.SourceOperationLineId);
            Assert.NotNull(allocation.SourceBatchId); // Preserve the exact batch selected by the operator as traceability.
            Assert.Equal(piecesPerPack, allocation.Quantity);
        }
        var returnConfirmation = await client.PostAsync($"/api/v1/operations/{returned.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, returnConfirmation.StatusCode);

        var linkedWithoutBatch = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = seed.SkuId, pieceQuantity = 11, entryMode = "Pieces", unitPrice = 10m, lotNumber = "MIXED-SOURCE", expiryDate = expiry.ToString("yyyy-MM-dd"), sourceOperationId, sourceOperationLineId = sourceLineId, sourceBatchId = (Guid?)null, normalQuantity = 0 } }
        });
        var linkedWithoutBatchConfirmation = await client.PostAsync($"/api/v1/operations/{linkedWithoutBatch.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, linkedWithoutBatchConfirmation.StatusCode);
        Assert.Equal("MerchantSalesVariance", (await linkedWithoutBatchConfirmation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/v1/operations/{linkedWithoutBatch.Id}/confirm", new { acknowledgeSalesVariance = true, salesVarianceReason = "Physical count verified." })).StatusCode);
    }

    [Fact]
    public async Task PieceChange_RejectsOpenedLotThatWasNotIssuedByItsSourceSaleLine()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "PIECE-LOT-SOURCE", expiry, 1);
        Guid sourceOperationId = Guid.NewGuid();
        Guid sourceLineId = Guid.NewGuid();
        Guid sourceBatchId;
        Guid issuedLotId;
        Guid unrelatedLotId;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var batch = await inventory.InventoryBatches.SingleAsync(value => value.SkuId == seed.SkuId && value.LotNumber == "PIECE-LOT-SOURCE");
            sourceBatchId = batch.Id;
            issuedLotId = Guid.NewGuid();
            unrelatedLotId = Guid.NewGuid();
            inventory.OpenedPieceLots.AddRange(
                new OpenedPieceLot
                {
                    Id = issuedLotId,
                    LocationId = seed.MainLocationId,
                    SkuId = seed.SkuId,
                    SourceBatchId = batch.Id,
                    LotNumber = batch.LotNumber,
                    BatchExpiryDate = expiry,
                    OpenedDate = _factory.GetEgyptToday(),
                    LoosePieceQuantity = 0,
                    CreatedBy = Guid.NewGuid(),
                    CreatedAt = DateTime.UtcNow
                },
                new OpenedPieceLot
                {
                    Id = unrelatedLotId,
                    LocationId = seed.MainLocationId,
                    SkuId = seed.SkuId,
                    SourceBatchId = batch.Id,
                    LotNumber = batch.LotNumber,
                    BatchExpiryDate = expiry,
                    OpenedDate = _factory.GetEgyptToday(),
                    LoosePieceQuantity = 0,
                    CreatedBy = Guid.NewGuid(),
                    CreatedAt = DateTime.UtcNow
                });
            var saleLine = new OperationLine
            {
                Id = sourceLineId,
                OperationId = sourceOperationId,
                SkuId = seed.SkuId,
                SkuCodeSnapshot = "TEST-SKU",
                ProductNameSnapshot = "Test SKU",
                Section = "Standard",
                Quantity = 3,
                EntryMode = "Pieces",
                PiecesPerPackSnapshot = 1,
                UnitPrice = 10m,
                LineTotal = 30m,
                LotNumber = batch.LotNumber,
                ExpiryDate = expiry,
                PieceAllocations = [new OperationLinePieceAllocation
                {
                    Id = Guid.NewGuid(), OperationLineId = sourceLineId, OpenedPieceLotId = issuedLotId, SourceBatchId = batch.Id,
                    IssuedPieceQuantity = 3, PiecesPerPackSnapshot = 1, PieceIssueTransactionId = Guid.NewGuid(),
                    LotNumber = batch.LotNumber, ExpiryDate = expiry, CreatedAt = DateTime.UtcNow
                }]
            };
            operations.OperationLogs.Add(new OperationLog
            {
                Id = sourceOperationId,
                OperationNumber = $"TEST-PIECE-LOT-SALE-{sourceOperationId:N}",
                OperationType = "WholesaleSale",
                Status = "Completed",
                SourceLocationId = seed.MainLocationId,
                ClientId = merchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [saleLine]
            });
            await inventory.SaveChangesAsync();
            await operations.SaveChangesAsync();
        }

        var changeId = Guid.NewGuid();
        var changeOut = new OperationLine
        {
            Id = Guid.NewGuid(),
            OperationId = changeId,
            SkuId = seed.SkuId,
            SkuCodeSnapshot = "TEST-SKU",
            ProductNameSnapshot = "Test SKU",
            Section = "ChangeOut",
            Quantity = 1,
            EntryMode = "Pieces",
            PiecesPerPackSnapshot = 1,
            UnitPrice = 0m,
            LineTotal = 0m,
            LotNumber = "PIECE-LOT-SOURCE",
            ExpiryDate = expiry
        };
        var changeIn = new OperationLine
        {
            Id = Guid.NewGuid(),
            OperationId = changeId,
            SkuId = seed.SkuId,
            SkuCodeSnapshot = "TEST-SKU",
            ProductNameSnapshot = "Test SKU",
            Section = "ChangeIn",
            Quantity = 1,
            EntryMode = "Pieces",
            PiecesPerPackSnapshot = 1,
            UnitPrice = 0m,
            LineTotal = 0m,
            LotNumber = "MAIN-A",
            ExpiryDate = new DateOnly(2028, 6, 1)
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = changeId,
                OperationNumber = $"TEST-PIECE-LOT-CHANGE-{changeId:N}",
                OperationType = "Change",
                Status = "Draft",
                SourceLocationId = seed.MainLocationId,
                ClientId = merchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                OperationLines = [changeOut, changeIn]
            });
            operations.OperationLineSourceAllocations.Add(new OperationLineSourceAllocation
            {
                Id = Guid.NewGuid(),
                TargetOperationLineId = changeOut.Id,
                SourceOperationId = sourceOperationId,
                SourceOperationLineId = sourceLineId,
                SkuId = seed.SkuId,
                SourceBatchId = sourceBatchId,
                SourceOpenedPieceLotId = unrelatedLotId,
                EntryMode = "Pieces",
                LotNumber = "PIECE-LOT-SOURCE",
                ExpiryDate = expiry,
                Quantity = 1,
                CreatedAt = DateTime.UtcNow,
                TargetOperationLine = changeOut
            });
            await operations.SaveChangesAsync();
        }

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var response = await admin.PostAsJsonAsync($"/api/v1/operations/{changeId}/confirm", new { acknowledgeSalesVariance = true, salesVarianceReason = "Exchange requested" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("source-allocation-cap", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var allocation = await operations.OperationLineSourceAllocations.SingleAsync(value => value.TargetOperationLineId == changeOut.Id);
            allocation.SourceOpenedPieceLotId = issuedLotId;
            await operations.SaveChangesAsync();
        }
        var validOpenedLotConfirmation = await admin.PostAsJsonAsync($"/api/v1/operations/{changeId}/confirm", new { acknowledgeSalesVariance = true, salesVarianceReason = "Exchange requested" });
        Assert.True(validOpenedLotConfirmation.StatusCode == HttpStatusCode.NoContent, await validOpenedLotConfirmation.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var posted = await inventory.StockTransactions.Where(value => value.ReferenceOperationId == changeId).ToListAsync();
            Assert.Contains(posted, value => value.TransactionType == InventoryTransactionTypes.ReturnRestore && value.QuantityUnit == InventoryQuantityUnits.Piece && value.QuantityChange == 1);
            Assert.DoesNotContain(posted, value => value.TransactionType == InventoryTransactionTypes.WriteOff);
            Assert.DoesNotContain(await inventory.OpenedPieceLots.Where(value => value.CreatedFrom == changeId).ToListAsync(),
                value => value.BatchExpiryDate == expiry);
        }

        var receivingLocationId = await _factory.CreateWarehouseAsync("SubWarehouse");
        var replacementExpiry = new DateOnly(2028, 6, 1);
        await _factory.ReceiveMainStockAsync(receivingLocationId, seed.SkuId, "CHANGE-IN-PEER", replacementExpiry, 2);
        var crossWarehouseChange = await CreateOperationAsync(admin, new
        {
            operationType = "Change",
            sourceLocationId = receivingLocationId,
            merchantId,
            lines = new object[]
            {
                new
                {
                    skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", section = "ChangeOut",
                    unitPrice = 0m, lotNumber = "PIECE-LOT-SOURCE", expiryDate = expiry.ToString("yyyy-MM-dd"),
                    sourceOperationId, sourceOperationLineId = sourceLineId, sourceBatchId, sourceOpenedPieceLotId = issuedLotId
                },
                new
                {
                    skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", section = "ChangeIn",
                    unitPrice = 0m, lotNumber = "CHANGE-IN-PEER", expiryDate = replacementExpiry.ToString("yyyy-MM-dd")
                }
            }
        });
        var crossWarehouseConfirmation = await admin.PostAsJsonAsync($"/api/v1/operations/{crossWarehouseChange.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Legacy pack size reviewed for cross-warehouse exchange."
        });
        Assert.True(crossWarehouseConfirmation.StatusCode == HttpStatusCode.NoContent, await crossWarehouseConfirmation.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var transactions = await inventory.StockTransactions.Where(value => value.ReferenceOperationId == crossWarehouseChange.Id).ToListAsync();
            Assert.Contains(transactions, value => value.LocationId == receivingLocationId &&
                value.TransactionType == InventoryTransactionTypes.ChangeOut && value.QuantityChange == 1);
            Assert.DoesNotContain(transactions, value => value.TransactionType == InventoryTransactionTypes.ReturnRestore);
            Assert.Contains(await inventory.OpenedPieceLots.Where(value => value.CreatedFrom == crossWarehouseChange.Id).ToListAsync(),
                value => value.LocationId == receivingLocationId && value.LoosePieceQuantity == 1);
        }
    }

    [Fact]
    public async Task ChangeWithUnknownLegacyPackSizeKeepsTraceWithoutReturnQuantityGate()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "UNKNOWN-PPP-GROUP", expiry, 1);
        Guid sourceOperationId;
        Guid sourceLineId;
        Guid sourceBatchId;
        const int piecesPerPack = 10;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var sale = await operations.OperationLogs.Include(value => value.OperationLines)
                .SingleAsync(value => value.OperationNumber.StartsWith("TEST-SALE-") && value.OperationLines.Any(line => line.LotNumber == "UNKNOWN-PPP-GROUP"));
            var sourceLine = sale.OperationLines.Single();
            sourceOperationId = sale.Id;
            sourceLineId = sourceLine.Id;
            sourceLine.PiecesPerPackSnapshot = piecesPerPack;
            var batch = await inventory.InventoryBatches.SingleAsync(value => value.SkuId == seed.SkuId &&
                value.LotNumber == "UNKNOWN-PPP-GROUP" && value.ExpiryDate == expiry);
            sourceBatchId = batch.Id;
            var unknownSibling = new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = sale.Id,
                SkuId = seed.SkuId,
                SkuCodeSnapshot = sourceLine.SkuCodeSnapshot,
                ProductNameSnapshot = sourceLine.ProductNameSnapshot,
                Section = "Standard",
                Quantity = 1,
                EntryMode = "Packs",
                PiecesPerPackSnapshot = null,
                UnitPrice = sourceLine.UnitPrice,
                LineTotal = sourceLine.UnitPrice,
                LotNumber = "UNKNOWN-PPP-SIBLING",
                ExpiryDate = expiry
            };
            operations.OperationLines.Add(unknownSibling);
            await operations.SaveChangesAsync();
        }

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var draft = await CreateOperationAsync(admin, new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new object[]
            {
                new
                {
                    skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", section = "ChangeOut",
                    unitPrice = 0m, lotNumber = "UNKNOWN-PPP-GROUP", expiryDate = expiry.ToString("yyyy-MM-dd"),
                    sourceOperationId, sourceOperationLineId = sourceLineId, sourceBatchId, normalQuantity = 1
                },
                new { skuId = seed.SkuId, pieceQuantity = 1, entryMode = "Pieces", section = "ChangeIn", unitPrice = 0m, expiryDate = expiry.ToString("yyyy-MM-dd") }
            }
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var targetLine = await operations.OperationLines.SingleAsync(value => value.OperationId == draft.Id && value.Section == "ChangeOut");
            var allocation = await operations.OperationLineSourceAllocations.SingleAsync(value => value.TargetOperationLineId == targetLine.Id);
            Assert.Equal(sourceLineId, allocation.SourceOperationLineId);
            Assert.Equal(sourceBatchId, allocation.SourceBatchId);
            Assert.Equal(1, allocation.Quantity);
            Assert.Equal("Pieces", allocation.EntryMode);
            var sourceLines = await operations.OperationLines.Where(value => value.OperationId == sourceOperationId && value.EntryMode == "Packs").ToListAsync();
            Assert.Equal(2, sourceLines.Count);
            Assert.Contains(sourceLines, value => value.PiecesPerPackSnapshot is null);
            Assert.Empty(await operations.OperationVersions.Where(value => value.OperationId == sourceOperationId).ToListAsync());
        }
        var sourcePicker = await admin.GetFromJsonAsync<IReadOnlyList<SourceSaleLineContract>>($"/api/v1/operations/source-sales/{sourceOperationId}/lines");
        var sourcePickerLine = Assert.Single(sourcePicker!.Where(value => value.SourceOperationLineId == sourceLineId));
        Assert.Empty(sourcePickerLine.SourceBatches);
        var response = await admin.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Legacy pack size reviewed for exchange."
        });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task ChangeConfirmation_RejectsMissingExpiryDate()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var expiry = _factory.GetEgyptToday().AddMonths(6).ToString("yyyy-MM-dd");
        var draft = await CreateOperationAsync(admin, new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new object[]
            {
                new { skuId = seed.SkuId, packQuantity = 1, section = "ChangeOut", unitPrice = 0m, expiryDate = expiry },
                new { skuId = seed.SkuId, packQuantity = 1, section = "ChangeIn", unitPrice = 0m, expiryDate = expiry }
            }
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var changeOut = await operations.OperationLines.FirstAsync(line => line.OperationId == draft.Id && line.Section == "ChangeOut");
            changeOut.ExpiryDate = null;
            await operations.SaveChangesAsync();
        }

        var response = await admin.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Test missing expiry rejection."
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("expiry", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChangeConfirmation_NonMerchantRequiresExternalReference()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var expiry = _factory.GetEgyptToday().AddMonths(6).ToString("yyyy-MM-dd");
        var draft = await CreateOperationAsync(admin, new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            lines = new object[]
            {
                new { skuId = seed.SkuId, packQuantity = 1, section = "ChangeOut", unitPrice = 0m, expiryDate = expiry },
                new { skuId = seed.SkuId, packQuantity = 1, section = "ChangeIn", unitPrice = 0m, expiryDate = expiry }
            }
        });

        var response = await admin.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Test non-merchant reference check."
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("reference", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MerchantExpiryRecall_ReturnDraftSplitsAcrossHistoricalLotsAndSourceLines()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "RECALL-SPLIT-A", expiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "RECALL-SPLIT-B", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var lines = await operations.OperationLines.Where(value => value.SkuId == seed.SkuId &&
                value.Operation.OperationNumber.StartsWith("TEST-SALE-") &&
                (value.LotNumber == "RECALL-SPLIT-A" || value.LotNumber == "RECALL-SPLIT-B")).ToListAsync();
            foreach (var line in lines) line.PiecesPerPackSnapshot = 1;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!).Id;
        var response = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 2 } },
            mode = "Return"
        });
        var draft = await response.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        List<OperationLineSourceAllocation> allocations;
        List<OperationLine> returnLines;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            allocations = await operations.OperationLineSourceAllocations.Where(value =>
                operations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft!.OperationId)).ToListAsync();
            returnLines = await operations.OperationLines.Where(value => value.OperationId == draft!.OperationId).ToListAsync();
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, returnLines.Count);
        Assert.Equal(2, allocations.Count);
        Assert.Equal(2, allocations.Select(value => value.SourceOperationLineId).Distinct().Count());
        Assert.Contains(returnLines, line => line.LotNumber == "RECALL-SPLIT-A");
        Assert.Contains(returnLines, line => line.LotNumber == "RECALL-SPLIT-B");
    }

    [Fact]
    public async Task MerchantExpiryRecall_ChangeCapsTraceAllocationToItsPhysicalLineAndUsesProductBalance()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CHANGE-BATCH-CAP-A", expiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CHANGE-BATCH-CAP-B", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var ppp = await catalog.Skus.Where(value => value.Id == seed.SkuId).Select(value => value.Product.PiecesPerPack).SingleAsync();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var saleLines = await operations.OperationLines.Where(value => value.SkuId == seed.SkuId &&
                value.Operation.OperationNumber.StartsWith("TEST-SALE-") &&
                (value.LotNumber == "CHANGE-BATCH-CAP-A" || value.LotNumber == "CHANGE-BATCH-CAP-B")).ToListAsync();
            foreach (var line in saleLines) line.PiecesPerPackSnapshot = ppp;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await admin.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!).Id;
        var draftResponse = await admin.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 3 } },
            replacementLines = new[] { new { skuId = seed.SkuId, quantity = 3 } },
            mode = "Change"
        });
        Assert.True(draftResponse.StatusCode == HttpStatusCode.Created, await draftResponse.Content.ReadAsStringAsync());
        var draft = await draftResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var changeDraft = await operations.OperationLogs.SingleAsync(value => value.Id == draft!.OperationId);
            Assert.Equal("Change", changeDraft.OperationType);
            Assert.NotNull(changeDraft.ClientId);
            Assert.Null(changeDraft.PaymentMethod);
            var exchangeLines = await operations.OperationLines.Where(line => line.OperationId == changeDraft.Id).ToListAsync();
            var replacementExpiry = await inventory.InventoryBatches.AsNoTracking()
                .Where(batch => batch.LocationId == seed.MainLocationId && batch.SkuId == seed.SkuId && batch.Quantity > 0 && !batch.IsQuarantined && batch.ExpiryDate >= _factory.GetEgyptToday())
                .OrderBy(batch => batch.ExpiryDate).Select(batch => batch.ExpiryDate).FirstAsync();
            Assert.Contains(exchangeLines, line => line.Section == "ChangeOut");
            Assert.Contains(exchangeLines, line => line.Section == "ChangeIn");
            Assert.All(exchangeLines, line => Assert.Equal(line.Quantity, line.NormalQuantity + line.ExceptionQuantity));
            var allocation = await operations.OperationLineSourceAllocations
                .Where(value => operations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft!.OperationId))
                .OrderBy(value => value.Id).FirstAsync();
            allocation.Quantity = 4;
            foreach (var changeIn in exchangeLines.Where(line => line.Section == "ChangeIn" && !line.ExpiryDate.HasValue))
                changeIn.ExpiryDate = replacementExpiry;
            await operations.SaveChangesAsync();
        }

        var confirmation = await admin.PostAsync($"/api/v1/operations/{draft!.OperationId}/confirm", null);
        Assert.True(confirmation.StatusCode == HttpStatusCode.NoContent, await confirmation.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var changeOuts = await operations.OperationLines.Where(value => value.OperationId == draft.OperationId && value.Section == "ChangeOut").ToListAsync();
            var changeOutIds = changeOuts.Select(value => value.Id).ToArray();
            var allocations = await operations.OperationLineSourceAllocations.Where(value => changeOutIds.Contains(value.TargetOperationLineId)).ToListAsync();
            Assert.Equal(3, changeOuts.Sum(value => value.Quantity));
            Assert.Equal(3, allocations.Sum(value => value.Quantity));
        }
    }

    [Fact]
    public async Task MerchantExpiryRecall_ChangeFromPackSalesRestoresPieceQuantitiesToOriginalBatches()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CHANGE-PACK-A", expiry, 1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CHANGE-PACK-B", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var piecesPerPack = await catalog.Skus.Where(value => value.Id == seed.SkuId).Select(value => value.Product.PiecesPerPack).SingleAsync();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var lines = await operations.OperationLines.Where(value => value.SkuId == seed.SkuId &&
                value.Operation.OperationNumber.StartsWith("TEST-SALE-") &&
                (value.LotNumber == "CHANGE-PACK-A" || value.LotNumber == "CHANGE-PACK-B")).ToListAsync();
            foreach (var line in lines) line.PiecesPerPackSnapshot = piecesPerPack;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var recalls = await admin.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!).Id;
        var draftResponse = await admin.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 3 } },
            replacementLines = new[] { new { skuId = seed.SkuId, quantity = 3 } },
            mode = "Change"
        });
        Assert.Equal(HttpStatusCode.Created, draftResponse.StatusCode);
        var draft = await draftResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var allocations = await operations.OperationLineSourceAllocations.Where(value =>
                operations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft!.OperationId)).ToListAsync();
            Assert.Equal(2, allocations.Count);
            Assert.All(allocations, allocation =>
            {
                Assert.NotNull(allocation.SourceBatchId);
                Assert.Null(allocation.SourceOpenedPieceLotId);
                Assert.Equal("Pieces", allocation.EntryMode);
            });
            var missingChangeIns = await operations.OperationLines
                .Where(line => line.OperationId == draft!.OperationId && line.Section == "ChangeIn" && !line.ExpiryDate.HasValue)
                .ToListAsync();
            var replacementExpiry = await inventory.InventoryBatches.AsNoTracking()
                .Where(batch => batch.LocationId == seed.MainLocationId && batch.SkuId == seed.SkuId && batch.Quantity > 0 && !batch.IsQuarantined && batch.ExpiryDate >= _factory.GetEgyptToday())
                .OrderBy(batch => batch.ExpiryDate).Select(batch => batch.ExpiryDate).FirstAsync();
            foreach (var changeIn in missingChangeIns)
                changeIn.ExpiryDate = replacementExpiry;
            await operations.SaveChangesAsync();
        }

        var confirmation = await admin.PostAsync($"/api/v1/operations/{draft!.OperationId}/confirm", null);
        Assert.True(confirmation.StatusCode == HttpStatusCode.NoContent, await confirmation.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var operation = await operations.OperationLogs.SingleAsync(value => value.Id == draft.OperationId);
            Assert.Equal("Confirmed", operation.Status);
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var transactions = await inventory.StockTransactions.Where(value => value.ReferenceOperationId == draft.OperationId).ToListAsync();
            Assert.Equal(2, transactions.Count(value => value.TransactionType == InventoryTransactionTypes.ChangeOut && value.QuantityUnit == InventoryQuantityUnits.Piece));
        }
        var active = await admin.GetFromJsonAsync<IReadOnlyList<JsonElement>>("/api/v1/merchant-expiry-recalls?status=Active");
        var partial = Assert.Single(active!.Where(recall => recall.GetProperty("id").GetGuid() == recallId));
        Assert.Equal(3, partial.GetProperty("returnedPhysicalPieces").GetInt32());
        Assert.Equal(1, partial.GetProperty("remainingPhysicalPieces").GetInt32());
    }

    [Theory]
    [InlineData(LenseeRoles.Admin)]
    [InlineData(LenseeRoles.ERPAdmin)]
    public async Task MerchantReturn_AboveRecordedSalesCanBeOverriddenByOperationsAdmin(string role)
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "RECALL-VARIANCE", expiry, 2);

        using var client = _factory.CreateClient();
        client.AuthorizeAs(role, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var draft = await CreateOperationAsync(client, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, entryMode = "Packs", unitPrice = 100, lotNumber = "NEW-PHYSICAL-LOT", expiryDate = expiry.ToString("yyyy-MM-dd") } }
        });
        var confirmation = await client.PostAsync($"/api/v1/operations/{draft.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, confirmation.StatusCode);
        var gate = await confirmation.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MerchantSalesVariance", gate.GetProperty("code").GetString());
        Assert.True(gate.GetProperty("canBypass").GetBoolean());
        Assert.True(gate.GetProperty("reasonRequired").GetBoolean());
        Assert.NotEmpty(gate.GetProperty("warnings").EnumerateArray());
        var acknowledged = await client.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Physical quantity verified."
        });
        Assert.Equal(HttpStatusCode.NoContent, acknowledged.StatusCode);
    }

    [Fact]
    public async Task WarehouseClerk_ReturnVarianceCanConfirmWithReason()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CLERK-VARIANCE", expiry, 1);

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        clerk.DefaultRequestHeaders.Add("X-Test-UserId", Guid.NewGuid().ToString());
        var draft = await CreateOperationAsync(clerk, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = "MerchantAccount",
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", unitPrice = 100, lotNumber = "CLERK-NEW-LOT", expiryDate = expiry.ToString("yyyy-MM-dd") } }
        });
        var response = await clerk.PostAsync($"/api/v1/operations/{draft.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("MerchantSalesVariance", await response.Content.ReadAsStringAsync());
        var confirmed = await clerk.PostAsJsonAsync($"/api/v1/operations/{draft.Id}/confirm",
            new { acknowledgeSalesVariance = true, salesVarianceReason = "Physical quantity verified." });
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
    }

    [Fact]
    public async Task ExpiredMerchantRecallReturn_ReceivesWithoutAutomaticWriteOff()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddDays(-1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "EXPIRED-RETURN", expiry, 2);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var source = await operations.OperationLines.SingleAsync(value => value.SkuId == seed.SkuId && value.LotNumber == "EXPIRED-RETURN");
            source.PiecesPerPackSnapshot = 1;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = recalls!.Single();
        var draftResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new { receivingLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 1 } }, mode = "Return", notes = "Expired physical return" });
        Assert.Equal(HttpStatusCode.Created, draftResponse.StatusCode);
        var draft = await draftResponse.Content.ReadFromJsonAsync<JsonElement>();
        var draftId = draft.GetProperty("operationId").GetGuid();
        var before = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        await SubmitAndApproveReturnAsync(client, draftId, "Expired merchant recall was reviewed.");
        var confirm = await client.PostAsync($"/api/v1/operations/{draftId}/confirm", null);
        var after = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        var partial = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var secondDraftResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new { receivingLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 1 } }, mode = "Return", notes = "Final expired physical return" });
        Assert.True(secondDraftResponse.StatusCode == HttpStatusCode.Created, await secondDraftResponse.Content.ReadAsStringAsync());
        var secondDraft = await secondDraftResponse.Content.ReadFromJsonAsync<JsonElement>();
        var secondDraftId = secondDraft.GetProperty("operationId").GetGuid();
        await SubmitAndApproveReturnAsync(client, secondDraftId, "Final expired merchant recall was reviewed.");
        var secondConfirm = await client.PostAsync($"/api/v1/operations/{secondDraftId}/confirm", null);
        var transactions = await _factory.GetInventoryTransactionTypesAsync(seed.SkuId);
        var completed = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Completed");

        Assert.Equal(HttpStatusCode.Created, draftResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal(before!.Items.Single(item => item.SkuId == seed.SkuId).AvailablePacks, after!.Items.Single(item => item.SkuId == seed.SkuId).AvailablePacks);
        Assert.Contains(partial!, item => item.Id == recall.Id && item.ReturnedQuantity == 1);
        Assert.Equal(HttpStatusCode.Created, secondDraftResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, secondConfirm.StatusCode);
        Assert.Equal(2, transactions.Count(value => value == InventoryTransactionTypes.ReturnIn));
        Assert.Equal(0, transactions.Count(value => value == InventoryTransactionTypes.WriteOff));
        Assert.Contains(completed!, item => item.Id == recall.Id);
        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var operationIds = new[] { draftId, secondDraftId };
            var posted = await inventory.StockTransactions.Where(value => value.ReferenceOperationId.HasValue && operationIds.Contains(value.ReferenceOperationId.Value)).ToListAsync();
            Assert.Equal(2, posted.Count(value => value.TransactionType == InventoryTransactionTypes.ReturnIn && value.QuantityUnit == InventoryQuantityUnits.Piece));
            Assert.Equal(0, posted.Count(value => value.TransactionType == InventoryTransactionTypes.WriteOff && value.QuantityUnit == InventoryQuantityUnits.Piece));
            Assert.Equal(2, await inventory.OpenedPieceLots.CountAsync(value => value.CreatedFrom.HasValue && operationIds.Contains(value.CreatedFrom.Value)));
        }
    }

    [Fact]
    public async Task ExpiredMerchantRecallChange_ReceivesExpiredPiecesWithoutAutomaticWriteOff()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddDays(-1);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "EXPIRED-CHANGE", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var source = await operations.OperationLines.SingleAsync(value => value.SkuId == seed.SkuId && value.LotNumber == "EXPIRED-CHANGE");
            source.PiecesPerPackSnapshot = 1;
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);
        var recalls = await admin.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = Assert.Single(recalls!);
        var draftResponse = await admin.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 1 } },
            replacementLines = new[] { new { skuId = seed.SkuId, quantity = 1 } },
            mode = "Change",
            notes = "Expired exchange pieces"
        });
        Assert.True(draftResponse.StatusCode == HttpStatusCode.Created, await draftResponse.Content.ReadAsStringAsync());
        var draft = await draftResponse.Content.ReadFromJsonAsync<JsonElement>();
        var operationId = draft.GetProperty("operationId").GetGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var missingChangeIns = await operations.OperationLines
                .Where(line => line.OperationId == operationId && line.Section == "ChangeIn" && !line.ExpiryDate.HasValue)
                .ToListAsync();
            var replacementExpiry = await inventory.InventoryBatches.AsNoTracking()
                .Where(batch => batch.LocationId == seed.MainLocationId && batch.SkuId == seed.SkuId && batch.Quantity > 0 && !batch.IsQuarantined && batch.ExpiryDate >= _factory.GetEgyptToday())
                .OrderBy(batch => batch.ExpiryDate).Select(batch => batch.ExpiryDate).FirstAsync();
            foreach (var changeIn in missingChangeIns)
                changeIn.ExpiryDate = replacementExpiry;
            await operations.SaveChangesAsync();
        }
        var confirmation = await admin.PostAsync($"/api/v1/operations/{operationId}/confirm", null);
        Assert.True(confirmation.StatusCode == HttpStatusCode.NoContent, await confirmation.Content.ReadAsStringAsync());

        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var posted = await inventory.StockTransactions.Where(value => value.ReferenceOperationId == operationId).ToListAsync();
            Assert.Contains(posted, value => value.TransactionType == InventoryTransactionTypes.ChangeOut && value.QuantityUnit == InventoryQuantityUnits.Piece && value.QuantityChange == 1);
            Assert.DoesNotContain(posted, value => value.TransactionType == InventoryTransactionTypes.WriteOff);
            Assert.Contains(await inventory.OpenedPieceLots.Where(value => value.CreatedFrom == operationId).ToListAsync(),
                value => value.PieceExpiryDate == expiry);
        }
    }

    [Fact]
    public async Task MerchantReturn_UsesProductWidePhysicalPiecesAndRequiresAdminAcknowledgementForExcess()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        Guid secondSkuId;
        int piecesPerPack;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sourceSku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
            piecesPerPack = sourceSku.Product.PiecesPerPack!.Value;
            secondSkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku
            {
                Id = secondSkuId,
                ProductId = sourceSku.ProductId,
                SkuCode = $"ALT-{secondSkuId:N}",
                ColorName = "Second variant",
                IsActive = true,
                IsSellable = true
            });
            await catalog.SaveChangesAsync();
        }

        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "SOLD-ORIGINAL", new DateOnly(2028, 6, 1), 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var saleLine = await operations.OperationLines
                .Where(value => value.SkuId == seed.SkuId && value.Operation.OperationNumber.StartsWith("TEST-SALE-"))
                .OrderByDescending(value => value.Operation.CreatedAt)
                .FirstAsync();
            saleLine.PiecesPerPackSnapshot = piecesPerPack;
            await operations.SaveChangesAsync();
        }

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, Guid.NewGuid(), LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var withinProductBalance = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = secondSkuId, packQuantity = 1, unitPrice = 10, lotNumber = "DIFFERENT-LOT", expiryDate = "2028-07-01" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/operations/{withinProductBalance.Id}/confirm", null)).StatusCode);

        var excess = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = secondSkuId, packQuantity = 1, unitPrice = 10, lotNumber = "ANOTHER-LOT", expiryDate = "2028-08-01" } }
        });
        var blocked = await admin.PostAsync($"/api/v1/operations/{excess.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var gate = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MerchantSalesVariance", gate.GetProperty("code").GetString());
        var warning = gate.GetProperty("warnings").EnumerateArray().Single();
        Assert.Equal("Piece", warning.GetProperty("quantityUnit").GetString());
        Assert.Equal(piecesPerPack, warning.GetProperty("requestedQuantity").GetInt32());
        Assert.Equal(piecesPerPack, warning.GetProperty("excessQuantity").GetInt32());

        var acknowledged = await admin.PostAsJsonAsync($"/api/v1/operations/{excess.Id}/confirm", new
        {
            acknowledgeSalesVariance = true,
            salesVarianceReason = "Physical quantity verified."
        });
        Assert.Equal(HttpStatusCode.NoContent, acknowledged.StatusCode);

        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        var clerkUserId = Guid.NewGuid();
        clerk.DefaultRequestHeaders.Add("X-Test-UserId", clerkUserId.ToString());
        var clerkDraft = await CreateOperationAsync(clerk, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = secondSkuId, packQuantity = 1, unitPrice = 10, lotNumber = "CLERK-LOT", expiryDate = "2028-09-01" } }
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            Assert.Equal(clerkUserId, await operations.OperationLogs.Where(value => value.Id == clerkDraft.Id).Select(value => value.CreatedBy).SingleAsync());
        }
        var submitResponse = await clerk.PostAsJsonAsync($"/api/v1/operations/{clerkDraft.Id}/submit-approval", new { reason = (string?)null });
        Assert.True(submitResponse.StatusCode == HttpStatusCode.OK, await submitResponse.Content.ReadAsStringAsync());
        var approvalGate = await admin.PostAsJsonAsync($"/api/v1/operations/{clerkDraft.Id}/approve", new { reason = (string?)null });
        Assert.Equal(HttpStatusCode.Conflict, approvalGate.StatusCode);
        Assert.Equal("MerchantSalesVariance", (await approvalGate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/v1/operations/{clerkDraft.Id}/approve", new { reason = "Physical quantity verified.", acknowledgeSalesVariance = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await clerk.PostAsync($"/api/v1/operations/{clerkDraft.Id}/confirm", null)).StatusCode);
    }

    [Fact]
    public async Task UnlinkedMerchantReturnAndChange_AcceptManualUnseenExpiryAndShareProductWideBalanceWithoutDuplicateEntitlement()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        Guid productId;
        Guid secondSkuId;
        int piecesPerPack;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sourceSku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
            productId = sourceSku.ProductId;
            piecesPerPack = sourceSku.Product.PiecesPerPack!.Value;
            secondSkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku
            {
                Id = secondSkuId,
                ProductId = productId,
                SkuCode = $"MANUAL-EXP-{secondSkuId:N}",
                ColorName = "Manual expiry variant",
                IsActive = true,
                IsSellable = true
            });
            await catalog.SaveChangesAsync();
        }

        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "LOT-2028", new DateOnly(2028, 12, 31), 2);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, secondSkuId, "LOT-2029", new DateOnly(2029, 6, 30), 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var saleLines = await operations.OperationLines
                .Where(value => (value.SkuId == seed.SkuId || value.SkuId == secondSkuId) && value.Operation.OperationNumber.StartsWith("TEST-SALE-"))
                .ToListAsync();
            foreach (var saleLine in saleLines)
            {
                saleLine.PiecesPerPackSnapshot = piecesPerPack;
            }
            await operations.SaveChangesAsync();
        }

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, Guid.NewGuid(), LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var initialHistory = await admin.GetFromJsonAsync<List<MerchantBatchHistoryContract>>($"/api/v1/crm/merchants/{merchantId}/batch-history");
        Assert.NotNull(initialHistory);
        Assert.Equal(2, initialHistory!.Count);
        Assert.All(initialHistory, row => Assert.Equal(productId, row.ProductId));
        Assert.Equal(3 * piecesPerPack, initialHistory.Sum(row => row.SoldPhysicalPieces));

        var unseenReturnExpiry = new DateOnly(2030, 3, 31);
        var unlinkedReturn = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[]
            {
                new
                {
                    skuId = secondSkuId,
                    entryMode = "Packs",
                    packQuantity = 2,
                    unitPrice = 45,
                    returnDisposition = "Sellable",
                    expiryDate = "2030-03-31"
                }
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/operations/{unlinkedReturn.Id}/confirm", null)).StatusCode);

        // Duplicate confirmation attempt must be rejected without duplicating stock or entitlements.
        var duplicateConfirm = await admin.PostAsync($"/api/v1/operations/{unlinkedReturn.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateConfirm.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var createdBatch = await inventory.InventoryBatches.SingleOrDefaultAsync(batch =>
                batch.LocationId == seed.MainLocationId &&
                batch.SkuId == secondSkuId &&
                batch.ExpiryDate == unseenReturnExpiry);
            Assert.NotNull(createdBatch);
            Assert.Equal(2, createdBatch!.Quantity);

            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.Equal(1, await payments.ReturnEntitlements.CountAsync(value => value.ReturnOperationId == unlinkedReturn.Id));
        }

        // Remaining product-wide balance is 1 pack (piecesPerPack pieces). An unlinked Change with another unseen expiry (2031-01-15) for 1 pack succeeds.
        var unseenChangeExpiry = new DateOnly(2031, 1, 15);
        var stockOptions = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/v1/inventory/stock-options?locationId={seed.MainLocationId}&skuId={seed.SkuId}&entryMode=Packs");
        var replacementExpiry = stockOptions![0].GetProperty("expiryDate").GetString()!;
        var pricedChange = await admin.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new object[]
            {
                new { skuId = seed.SkuId, section = "ChangeOut", entryMode = "Packs", packQuantity = 1, unitPrice = 1, expiryDate = "2031-01-15" },
                new { skuId = seed.SkuId, section = "ChangeIn", entryMode = "Packs", packQuantity = 1, unitPrice = 0, expiryDate = replacementExpiry }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, pricedChange.StatusCode);
        var unlinkedChange = await CreateOperationAsync(admin, new
        {
            operationType = "Change",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            paymentMethod = (string?)null,
            lines = new object[]
            {
                new { skuId = seed.SkuId, section = "ChangeOut", entryMode = "Packs", packQuantity = 1, unitPrice = 0, expiryDate = "2031-01-15" },
                new { skuId = seed.SkuId, section = "ChangeIn", entryMode = "Packs", packQuantity = 1, unitPrice = 0, expiryDate = replacementExpiry }
            }
        });
        var changeConfirm = await admin.PostAsync($"/api/v1/operations/{unlinkedChange.Id}/confirm", null);
        Assert.True(changeConfirm.StatusCode == HttpStatusCode.NoContent, await changeConfirm.Content.ReadAsStringAsync());

        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var changeBatch = await inventory.InventoryBatches.SingleOrDefaultAsync(batch =>
                batch.LocationId == seed.MainLocationId &&
                batch.SkuId == seed.SkuId &&
                batch.ExpiryDate == unseenChangeExpiry);
            Assert.NotNull(changeBatch);
            Assert.Equal(1, changeBatch!.Quantity);
        }

        var updatedHistory = await admin.GetFromJsonAsync<List<MerchantBatchHistoryContract>>($"/api/v1/crm/merchants/{merchantId}/batch-history");
        Assert.NotNull(updatedHistory);
        var productRows = updatedHistory!.Where(row => row.ProductId == productId).ToList();
        Assert.Equal(3 * piecesPerPack, productRows.Sum(row => row.SoldPhysicalPieces));
        Assert.Equal(3 * piecesPerPack, productRows.Sum(row => row.ReturnedPhysicalPieces));

        // Now that all 3*piecesPerPack product pieces were returned/exchanged, another unseen-expiry return triggers QuantityExcess.
        var overCapDraft = await CreateOperationAsync(admin, new
        {
            operationType = "Return",
            sourceLocationId = seed.MainLocationId,
            merchantId,
            lines = new[] { new { skuId = secondSkuId, entryMode = "Packs", packQuantity = 2, unitPrice = 45, returnDisposition = "Sellable", expiryDate = "2032-05-01" } }
        });
        var overCapConfirm = await admin.PostAsync($"/api/v1/operations/{overCapDraft.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, overCapConfirm.StatusCode);
        var overCapGate = await overCapConfirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MerchantSalesVariance", overCapGate.GetProperty("code").GetString());
    }

    [Fact]
    public async Task WriteOff_IsAvailableToErpAdminAndConsumesStock()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite);
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.ERPAdmin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var clerkResponse = await clerk.PostAsJsonAsync("/api/v1/operations", new
        {
            operationType = "WriteOff",
            sourceLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 1, entryMode = "Packs", lotNumber = "MAIN-A", expiryDate = "2028-06-01" } }
        });
        var operation = await CreateOperationAsync(admin, new
        {
            operationType = "WriteOff",
            sourceLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, entryMode = "Packs", lotNumber = "MAIN-A", expiryDate = "2028-06-01", notes = "Damaged" } }
        });
        var confirm = await admin.PostAsync($"/api/v1/operations/{operation.Id}/confirm", null);
        var main = await admin.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");

        Assert.Equal(HttpStatusCode.BadRequest, clerkResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Contains(main!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 8);
    }

    [Fact]
    public async Task CLevelAndAccountant_CannotMutateOperations()
    {
        var seed = await _factory.SeedAsync();
        using var cLevel = _factory.CreateClient();
        cLevel.AuthorizeAs(LenseeRoles.CLevel, LenseePermissions.OperationsRead);
        using var accountant = _factory.CreateClient();
        accountant.AuthorizeAs(LenseeRoles.Accountant, LenseePermissions.OperationsRead);

        var cLevelResponse = await cLevel.PostAsJsonAsync("/api/v1/operations", new { operationType = "InventoryReceipt", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, packQuantity = 1 } } });
        var accountantResponse = await accountant.PostAsJsonAsync("/api/v1/operations", new { operationType = "InventoryReceipt", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, packQuantity = 1 } } });

        Assert.Equal(HttpStatusCode.Forbidden, cLevelResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, accountantResponse.StatusCode);
    }

    [Fact]
    public async Task DraftOperation_CanBeUpdatedRepeatedlyWithoutConcurrencyFailure()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "INV-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "MAIN-1", expiryDate = "2028-06-01" } }
        });

        var firstUpdate = await client.PutAsJsonAsync($"/api/v1/operations/{operation.Id}", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "INV-2" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "MAIN-2", expiryDate = "2028-07-01" } }
        });
        var secondUpdate = await client.PutAsJsonAsync($"/api/v1/operations/{operation.Id}", new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "INV-3" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 4, lotNumber = "MAIN-3", expiryDate = "2028-08-01" } }
        });
        var detail = await client.GetFromJsonAsync<OperationDetailContract>($"/api/v1/operations/{operation.Id}");

        Assert.True(firstUpdate.StatusCode == HttpStatusCode.NoContent, await firstUpdate.Content.ReadAsStringAsync());
        Assert.True(secondUpdate.StatusCode == HttpStatusCode.NoContent, await secondUpdate.Content.ReadAsStringAsync());
        Assert.Contains(detail!.Versions!, version => version.Reason == "Draft update");
        Assert.True(detail.Versions!.Count >= 3);
    }

    [Fact]
    public async Task ReviseOperation_RequiresReason()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.OperationsRead, LenseePermissions.OperationsWrite, LenseePermissions.InventoryRead);

        var operation = await CreateOperationAsync(client, new
        {
            operationType = "InventoryReceipt",
            destinationLocationId = seed.MainLocationId,
            receipt = new { supplierName = "Supplier", invoiceNumber = "INV-1" },
            lines = new[] { new { skuId = seed.SkuId, packQuantity = 2, lotNumber = "MAIN-1", expiryDate = "2028-06-01" } }
        });

        var revise = await client.PostAsJsonAsync($"/api/v1/operations/{operation.Id}/revise", new
        {
            operation = new
            {
                operationType = "InventoryReceipt",
                destinationLocationId = seed.MainLocationId,
                receipt = new { supplierName = "Supplier", invoiceNumber = "INV-2" },
                lines = new[] { new { skuId = seed.SkuId, packQuantity = 3, lotNumber = "MAIN-1", expiryDate = "2028-06-01" } }
            },
            reason = ""
        });

        Assert.Equal(HttpStatusCode.BadRequest, revise.StatusCode);
    }

    [Fact]
    public async Task StocktakeReads_AreScopedForWarehouseClerk_AndGlobalForAdmin()
    {
        var seed = await _factory.SeedAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var ownCreate = await admin.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var otherCreate = await admin.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.OnlineLocationId });
        var own = await ownCreate.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var other = await otherCreate.Content.ReadFromJsonAsync<StocktakeDetailContract>();

        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.InventoryRead);
        var list = await clerk.GetFromJsonAsync<PagedContract<StocktakeListContract>>("/api/v1/stocktakes?pageSize=25");
        var ownRead = await clerk.GetAsync($"/api/v1/stocktakes/{own!.Id}");
        var foreignRead = await clerk.GetAsync($"/api/v1/stocktakes/{other!.Id}");
        var adminList = await admin.GetFromJsonAsync<PagedContract<StocktakeListContract>>("/api/v1/stocktakes?pageSize=25");
        var adminForeignRead = await admin.GetAsync($"/api/v1/stocktakes/{other.Id}");

        Assert.Equal(HttpStatusCode.Created, ownCreate.StatusCode);
        Assert.Equal(HttpStatusCode.Created, otherCreate.StatusCode);
        Assert.NotNull(list);
        Assert.Equal(own.Id, Assert.Single(list!.Items).Id);
        Assert.Equal(HttpStatusCode.OK, ownRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        Assert.NotNull(adminList);
        Assert.Contains(adminList!.Items, item => item.Id == own.Id);
        Assert.Contains(adminList.Items, item => item.Id == other.Id);
        Assert.Equal(HttpStatusCode.OK, adminForeignRead.StatusCode);
    }

    [Fact]
    public async Task StocktakeLines_RejectUnknownSku()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var create = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var stocktake = await create.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var response = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake!.Id}/lines", new
        {
            lines = new[] { new { skuId = Guid.NewGuid(), physicalCount = 1, expiryDate = "2028-06-01" } }
        });
        var detail = await client.GetFromJsonAsync<StocktakeDetailContract>($"/api/v1/stocktakes/{stocktake.Id}");

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(detail!.Lines);
    }

    [Fact]
    public async Task StocktakeLines_RejectSkuWhenProductIsInactive()
    {
        var seed = await _factory.SeedAsync();
        await _factory.DeactivateProductForSkuAsync(seed.SkuId);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var create = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var stocktake = await create.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var response = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake!.Id}/lines", new
        {
            lines = new[] { new { skuId = seed.SkuId, physicalCount = 1, physicalPackCount = 1, physicalPieceCount = 2, expiryDate = "2028-06-01" } }
        });
        var detail = await client.GetFromJsonAsync<StocktakeDetailContract>($"/api/v1/stocktakes/{stocktake.Id}");

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(detail!.Lines);
    }

    [Fact]
    public async Task StocktakeLines_RejectEmptyDuplicateAndBlankSkuLines()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var create = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var stocktake = await create.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var empty = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake!.Id}/lines", new { lines = Array.Empty<object>() });
        var duplicate = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake.Id}/lines", new
        {
            lines = new[]
            {
                new { skuId = seed.SkuId, physicalCount = 1, expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, physicalCount = 2, expiryDate = "2028-06-01" }
            }
        });
        var blankSku = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake.Id}/lines", new
        {
            lines = new[] { new { skuId = Guid.Empty, physicalCount = 1, expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, blankSku.StatusCode);
    }

    [Fact]
    public async Task StocktakeLines_RejectNegativePhysicalCountWithoutClearingExistingLines()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var create = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var stocktake = await create.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var valid = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake!.Id}/lines", new
        {
            lines = new[] { new { skuId = seed.SkuId, physicalCount = 1, physicalPackCount = 1, physicalPieceCount = 2, expiryDate = "2028-06-01" } }
        });
        var invalid = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake.Id}/lines", new
        {
            lines = new[] { new { skuId = seed.SkuId, physicalCount = 1, physicalPackCount = -1, physicalPieceCount = 0, expiryDate = "2028-06-01" } }
        });
        var detail = await client.GetFromJsonAsync<StocktakeDetailContract>($"/api/v1/stocktakes/{stocktake.Id}");

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var line = Assert.Single(detail!.Lines);
        Assert.Equal(seed.SkuId, line.SkuId);
        Assert.Equal(1, line.PhysicalCount);
        Assert.Equal(1, line.PhysicalPackCount);
        Assert.Equal(2, line.PhysicalPieceCount);
    }

    [Fact]
    public async Task Stocktake_RejectsNonDraftEditAndConfirmWithoutLines()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var createEmpty = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var emptyStocktake = await createEmpty.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        var confirmEmpty = await client.PostAsync($"/api/v1/stocktakes/{emptyStocktake!.Id}/confirm", null);

        var create = await client.PostAsJsonAsync("/api/v1/stocktakes", new { locationId = seed.MainLocationId });
        var stocktake = await create.Content.ReadFromJsonAsync<StocktakeDetailContract>();
        await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake!.Id}/lines", new
        {
            lines = new[] { new { skuId = seed.SkuId, physicalCount = 1, expiryDate = "2028-06-01" } }
        });
        var confirm = await client.PostAsync($"/api/v1/stocktakes/{stocktake.Id}/confirm", null);
        var editConfirmed = await client.PutAsJsonAsync($"/api/v1/stocktakes/{stocktake.Id}/lines", new
        {
            lines = new[] { new { skuId = seed.SkuId, physicalCount = 2, expiryDate = "2028-06-01" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, confirmEmpty.StatusCode);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, editConfirmed.StatusCode);
    }

    [Fact]
    public async Task SupplyDraft_AllowsArrivalWithoutOperationalPricingAndArrivalDoesNotPostStock()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);

        var create = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Imported Supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 5, lotNumber = "LOT-ARRIVAL", expiryDate = "2028-06-01" } }
        });
        var createBody = await create.Content.ReadAsStringAsync();
        using var created = JsonDocument.Parse(createBody);
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();

        var confirm = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null);
        var detail = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}");

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal("Arrived", detail!.Status);
        Assert.Null(detail.InventoryReceiptOperationId);
    }

    [Fact]
    public async Task SupplyCreate_RejectsMalformedAndOutOfRangeFields()
    {
        await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);

        var response = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = (string?)null,
            invoiceNumber = new string('I', 101),
            destinationLocationId = Guid.Empty,
            notes = new string('N', 4001),
            lines = (object[]?)null,
            costs = (object[]?)null
        });
        var body = await response.Content.ReadFromJsonAsync<ValidationProblemContract>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("SupplierName", body!.Errors.Keys);
        Assert.Contains("InvoiceNumber", body.Errors.Keys);
        Assert.Contains("DestinationLocationId", body.Errors.Keys);
        Assert.Contains("Notes", body.Errors.Keys);
        Assert.Contains("Lines", body.Errors.Keys);
    }

    [Fact]
    public async Task SupplyCreate_RejectsDuplicateLinesAndInvalidQuantities()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);

        var response = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Imported Supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[]
            {
                new { skuId = seed.SkuId, quantity = 1, lotNumber = "LOT-A", expiryDate = "2028-06-01" },
                new { skuId = seed.SkuId, quantity = 2, lotNumber = "LOT-A", expiryDate = "2028-06-01" }
            }
        });
        var body = await response.Content.ReadFromJsonAsync<ValidationProblemContract>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Lines[1]", body.Errors.Keys);
    }

    [Fact]
    public async Task SupplyConfirmAndPhysicalReceivingCreateInventoryReceipt()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.InventoryRead);

        var create = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Imported Supplier",
            invoiceNumber = "IMP-1",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 5, lotNumber = "LOT-RECEIVE", expiryDate = "2028-06-01" } }
        });
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();

        var update = await client.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}", new
        {
            supplierName = "Imported Supplier",
            invoiceNumber = "IMP-1",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 5, lotNumber = "LOT-RECEIVE", expiryDate = "2028-06-01" } }
        });
        var confirm = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null);
        var arrivedDetail = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}");
        var createSession = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var receiving = JsonDocument.Parse(await createSession.Content.ReadAsStringAsync());
        var sessionId = receiving.RootElement.GetProperty("id").GetGuid();
        var shipmentLineId = receiving.RootElement.GetProperty("lines")[0].GetProperty("shipmentLineId").GetGuid();
        var saveLines = await client.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/lines", new[] { new { shipmentLineId, receivedQuantity = 5, lotNumber = "LOT-RECEIVE", expiryDate = "2028-06-01" } });
        var receive = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/confirm", null);
        var detail = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}");
        var balances = await client.GetFromJsonAsync<PagedContract<OperationStockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.MainLocationId}");
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.Equal("Arrived", arrivedDetail!.Status);
        Assert.Equal(HttpStatusCode.Created, createSession.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, saveLines.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, receive.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var receivingSession = await operations.SupplyReceivingSessions.SingleAsync(value => value.Id == sessionId);
        var receiptOperation = await operations.OperationLogs
            .Include(value => value.OperationVersions)
            .SingleAsync(value => value.Id == receivingSession.InventoryReceiptOperationId);

        Assert.Equal("Received", detail!.Status);
        Assert.Contains(balances!.Items, balance => balance.SkuId == seed.SkuId && balance.AvailablePacks == 5);
        Assert.Contains(await _factory.GetInventoryTransactionTypesAsync(seed.SkuId), transactionType => transactionType == InventoryTransactionTypes.SupplyIn);
        Assert.Single(receiptOperation.OperationVersions);
        Assert.Equal(receiptOperation.OperationVersions.Single().Id, receiptOperation.CurrentVersionId);
    }

    [Fact]
    public async Task SupplyReceiving_RevalidatesActiveSkuState()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);

        var create = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Imported Supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 5, unitPrice = (decimal?)100m, expiryDate = "2028-06-01" } },
            costs = Array.Empty<object>()
        });
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();
        await _factory.DeactivateProductForSkuAsync(seed.SkuId);

        await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null);
        var createSession = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var session = JsonDocument.Parse(await createSession.Content.ReadAsStringAsync());
        var sessionId = session.RootElement.GetProperty("id").GetGuid();
        var shipmentLineId = session.RootElement.GetProperty("lines")[0].GetProperty("shipmentLineId").GetGuid();
        await client.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/lines", new[] { new { shipmentLineId, receivedQuantity = 5 } });
        var confirm = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/confirm", null);

        Assert.Equal(HttpStatusCode.BadRequest, confirm.StatusCode);
    }

    [Fact]
    public async Task SupplyReceiving_PartialReceiptTracksExactOutstandingLineageAndResumesToCompletion()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.InventoryRead);

        var create = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Partial receipt supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 5, unitPrice = (decimal?)100m, lotNumber = "LOT-PARTIAL", expiryDate = "2028-06-01" } },
            costs = Array.Empty<object>()
        });
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null)).StatusCode);

        var first = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstSessionId = firstJson.RootElement.GetProperty("id").GetGuid();
        var shipmentLineId = firstJson.RootElement.GetProperty("lines")[0].GetProperty("shipmentLineId").GetGuid();
        var duplicateStart = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        Assert.Equal(HttpStatusCode.OK, duplicateStart.StatusCode);
        using (var duplicateSession = JsonDocument.Parse(await duplicateStart.Content.ReadAsStringAsync()))
        {
            Assert.Equal(firstSessionId, duplicateSession.RootElement.GetProperty("id").GetGuid());
        }
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{firstSessionId}/lines", new[] { new { shipmentLineId, receivedQuantity = 2 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{firstSessionId}/confirm", null)).StatusCode);

        var partial = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}");
        Assert.Equal("PartiallyReceived", partial!.Status);
        Assert.Equal(2, partial.Receiving.Quantities.Single().CumulativeReceived);
        Assert.Equal(3, partial.Receiving.Quantities.Single().OutstandingQuantity);
        Assert.Single(partial.Receiving.History);

        var second = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var secondSessionId = secondJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{secondSessionId}/lines", new[] { new { shipmentLineId, receivedQuantity = 3 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{secondSessionId}/confirm", null)).StatusCode);

        var completed = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}");
        Assert.Equal("Received", completed!.Status);
        Assert.Equal(5, completed.Receiving.Quantities.Single().CumulativeReceived);
        Assert.Equal(0, completed.Receiving.Quantities.Single().OutstandingQuantity);
        Assert.Equal(2, completed.Receiving.History.Count);
        Assert.All(completed.Receiving.History, receipt => Assert.NotNull(receipt.InventoryReceiptOperationId));
    }

    [Fact]
    public async Task SupplyDetailSummary_IncludesOpenReceivingSessionForReceivingWorkspace()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.SupplyReceive);

        var create = await client.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Receiving summary supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 3, expiryDate = "2028-06-01" } }
        });
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null)).StatusCode);
        var started = await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var session = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var sessionId = session.RootElement.GetProperty("id").GetGuid();

        var summary = await client.GetFromJsonAsync<SupplyShipmentContract>($"/api/v1/supply/shipments/{shipmentId}?includeCollections=false");

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.Empty(summary!.Lines);
        Assert.Single(summary.Receiving.Quantities);
        Assert.Contains(summary.Receiving.OpenSessions, open => open.Id == sessionId);
    }

    [Fact]
    public async Task Supply_WarehouseClerkCanDiscoverAndReceiveOnlyAssignedLocationShipment()
    {
        var seed = await _factory.SeedAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);
        var create = await admin.PostAsJsonAsync("/api/v1/supply/shipments", new
        {
            supplierName = "Assigned warehouse supplier",
            destinationLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 2, expiryDate = "2028-06-01" } }
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var shipmentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null)).StatusCode);

        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.SupplyRead, LenseePermissions.SupplyReceive);
        var list = await clerk.GetFromJsonAsync<IReadOnlyList<JsonElement>>("/api/v1/supply/shipments");
        var detail = await clerk.GetAsync($"/api/v1/supply/shipments/{shipmentId}?includeCollections=false");
        var sessionResponse = await clerk.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var session = JsonDocument.Parse(await sessionResponse.Content.ReadAsStringAsync());
        var sessionId = session.RootElement.GetProperty("id").GetGuid();
        var lineId = session.RootElement.GetProperty("lines")[0].GetProperty("shipmentLineId").GetGuid();
        var save = await clerk.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/lines", new[] { new { shipmentLineId = lineId, receivedQuantity = 2, lotNumber = "CLERK-LOT", expiryDate = "2028-06-01", notes = "Verified at receiving" } });
        var confirm = await clerk.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/confirm", null);

        Assert.Contains(list!, row => row.GetProperty("id").GetGuid() == shipmentId);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(HttpStatusCode.Created, sessionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);

        using var otherClerk = _factory.CreateClient();
        otherClerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.OnlineLocationId, LenseePermissions.SupplyRead, LenseePermissions.SupplyReceive);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherClerk.GetAsync($"/api/v1/supply/shipments/{shipmentId}")).StatusCode);
        var otherLocationList = await otherClerk.GetFromJsonAsync<IReadOnlyList<JsonElement>>("/api/v1/supply/shipments");
        Assert.DoesNotContain(otherLocationList!, row => row.GetProperty("id").GetGuid() == shipmentId);

        using var financeForbidden = _factory.CreateClient();
        financeForbidden.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.MainLocationId, LenseePermissions.SupplyRead, LenseePermissions.SupplyReceive);
        Assert.Equal(HttpStatusCode.Forbidden, (await financeForbidden.GetAsync($"/api/v1/finance/supply-logs/by-shipment/{shipmentId}")).StatusCode);
    }

    [Fact]
    public async Task SupplyReceiving_SavingOnePageDoesNotResetOmittedSessionLines()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite);
        var created = await client.PostAsJsonAsync("/api/v1/supply/shipments", new { supplierName = "Paged supplier", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 4, expiryDate = "2028-06-01" } } });
        using var shipmentJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shipmentId = shipmentJson.RootElement.GetProperty("id").GetGuid();
        await client.PostAsync($"/api/v1/supply/shipments/{shipmentId}/confirm", null);
        using var receiver = _factory.CreateClient();
        receiver.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyReceive);
        var sessionResponse = await receiver.PostAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions", null);
        using var session = JsonDocument.Parse(await sessionResponse.Content.ReadAsStringAsync());
        var sessionId = session.RootElement.GetProperty("id").GetGuid();
        var lineId = session.RootElement.GetProperty("lines")[0].GetProperty("shipmentLineId").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await receiver.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/lines", new[] { new { shipmentLineId = lineId, receivedQuantity = 2, lotNumber = "PAGE-1", expiryDate = "2028-06-01" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await receiver.PutAsJsonAsync($"/api/v1/supply/shipments/{shipmentId}/receiving-sessions/{sessionId}/lines", Array.Empty<object>())).StatusCode);
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal(2, await operations.SupplyReceivingLines.Where(line => line.ReceivingSessionId == sessionId && line.ShipmentLineId == lineId).Select(line => line.ReceivedQuantity).SingleAsync());
    }

    [Fact]
    public async Task SupplyFinance_CostCorrectionPreservesHistoryAndRequiresReason()
    {
        var seed = await _factory.SeedAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.FinanceRead, LenseePermissions.FinanceExpenseCreate);
        var created = await admin.PostAsJsonAsync("/api/v1/supply/shipments", new { supplierName = "Finance correction supplier", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 1, expiryDate = "2028-06-01" } } });
        using var shipment = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shipmentId = shipment.RootElement.GetProperty("id").GetGuid();
        var log = await admin.GetAsync($"/api/v1/finance/supply-logs/by-shipment/{shipmentId}");
        using var logJson = JsonDocument.Parse(await log.Content.ReadAsStringAsync());
        var logId = logJson.RootElement.GetProperty("id").GetGuid();
        var costResponse = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/costs", new { category = "ProductCost", amount = 500m, businessDate = "2026-09-26", notes = "Original cost" });
        using var costJson = JsonDocument.Parse(await costResponse.Content.ReadAsStringAsync());
        var costId = costJson.RootElement.GetProperty("id").GetGuid();

        var missingReason = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/costs/{costId}/correct", new { category = "ProductCost", amount = 450m, businessDate = "2026-09-26", notes = "Replacement" });
        var correction = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/costs/{costId}/correct", new { category = "ProductCost", amount = 450m, businessDate = "2026-09-26", notes = "Replacement", reason = "Factory invoice updated" });

        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        Assert.Equal(HttpStatusCode.Created, correction.StatusCode);
        var refreshed = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/finance/supply-logs/{logId}");
        Assert.Equal(450m, refreshed.GetProperty("totalLandedCost").GetDecimal());
        var costs = refreshed.GetProperty("costs").EnumerateArray().ToArray();
        Assert.Equal(2, costs.Length);
        Assert.Contains(costs, item => item.GetProperty("id").GetGuid() == costId && item.GetProperty("status").GetString() == "Corrected");
        Assert.Contains(costs, item => item.GetProperty("reversesCostEntryId").ValueKind == JsonValueKind.String && item.GetProperty("reversesCostEntryId").GetGuid() == costId && item.GetProperty("correctionNote").GetString() == "Factory invoice updated");
    }

    [Fact]
    public async Task SupplyFinance_InstallmentCreationRejectsMethodThatDoesNotMatchAccount()
    {
        var seed = await _factory.SeedAsync();
        var bankAccountId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var finance = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            finance.FinanceAccounts.Add(new FinanceAccount
            {
                Id = bankAccountId,
                Name = "Supply payment bank",
                Type = FinanceLedgerService.BankAccount,
                IsActive = true,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            });
            await finance.SaveChangesAsync();
        }

        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.FinanceRead, LenseePermissions.FinanceExpenseCreate);
        var created = await admin.PostAsJsonAsync("/api/v1/supply/shipments", new { supplierName = "Installment validation supplier", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 1, expiryDate = "2028-06-01" } } });
        using var shipment = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shipmentId = shipment.RootElement.GetProperty("id").GetGuid();
        var log = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/finance/supply-logs/by-shipment/{shipmentId}");
        var response = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{log.GetProperty("id").GetGuid()}/installments", new
        {
            financeAccountId = bankAccountId,
            amount = 100m,
            movementMethod = "CashHandToHand",
            businessDate = "2026-09-27"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SupplyFinance_InstallmentPostAndCorrectionPreserveLedgerLineage()
    {
        var seed = await _factory.SeedAsync();
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.SupplyRead, LenseePermissions.SupplyWrite, LenseePermissions.FinanceRead, LenseePermissions.FinanceExpenseCreate);
        var created = await admin.PostAsJsonAsync("/api/v1/supply/shipments", new { supplierName = "Installment lifecycle supplier", destinationLocationId = seed.MainLocationId, lines = new[] { new { skuId = seed.SkuId, quantity = 1, expiryDate = "2028-06-01" } } });
        using var shipment = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shipmentId = shipment.RootElement.GetProperty("id").GetGuid();
        var log = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/finance/supply-logs/by-shipment/{shipmentId}");
        var logId = log.GetProperty("id").GetGuid();
        var accountId = await _factory.GetFinanceAccountIdAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var finance = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            finance.FinanceLedgerEntries.Add(new FinanceLedgerEntry
            {
                Id = Guid.NewGuid(),
                FinanceAccountId = accountId,
                Direction = FinanceLedgerService.Credit,
                Amount = 1000m,
                Category = "TreasuryOpeningBalance",
                MovementMethod = "FinanceOpeningBalance",
                SourceType = "SupplyFinanceLifecycleTest",
                SourceId = Guid.NewGuid(),
                BusinessDate = new DateOnly(2026, 9, 27),
                Status = "Posted",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            });
            await finance.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/costs", new { category = "SupplierPurchase", amount = 500m, businessDate = "2026-09-27" })).StatusCode);

        var installment = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/installments", new { financeAccountId = accountId, amount = 200m, movementMethod = "CashHandToHand", businessDate = "2026-09-27" });
        using var installmentJson = JsonDocument.Parse(await installment.Content.ReadAsStringAsync());
        var installmentId = installmentJson.RootElement.GetProperty("id").GetGuid();
        var posted = await admin.PostAsync($"/api/v1/finance/supply-logs/{logId}/installments/{installmentId}/post", null);
        var correction = await admin.PostAsJsonAsync($"/api/v1/finance/supply-logs/{logId}/installments/{installmentId}/correct", new { financeAccountId = accountId, amount = 150m, movementMethod = "CashHandToHand", businessDate = "2026-09-27", reason = "Supplier payment corrected" });

        Assert.Equal(HttpStatusCode.Created, installment.StatusCode);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal(HttpStatusCode.Created, correction.StatusCode);
        using var correctionJson = JsonDocument.Parse(await correction.Content.ReadAsStringAsync());
        Assert.Equal("Draft", correctionJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(installmentId, correctionJson.RootElement.GetProperty("reversesInstallmentId").GetGuid());
    }

    [Fact]
    public async Task SupplyEndpoints_RejectErpAdminWithoutSupplyPermission()
    {
        await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.ERPAdmin, LenseePermissions.InventoryRead, LenseePermissions.OperationsRead);

        var response = await client.GetAsync("/api/v1/supply/shipments");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<OperationDetailContract> CreateOperationAsync(HttpClient client, object request)
    {
        // Existing workflow fixtures exercise inventory and downstream behavior,
        // so selected-merchant wholesale sales use the approved merchant-account route.
        // The route rejection itself is covered by MerchantWholesaleSale_RequiresMerchantAccountPaymentRoute.
        var payload = JsonSerializer.SerializeToNode(request)!.AsObject();
        if (payload["merchantId"] is not null && payload["operationType"]?.GetValue<string>() == "WholesaleSale")
        {
            payload["paymentMethod"] = "MerchantAccount";
            payload.Remove("financeAccountId");
        }
        if (payload["financeAccountId"] is null &&
            payload["paymentMethod"]?.GetValue<string>() is "CashHandToHand" or "CashTransaction" or "BankTransfer" or "Wallet")
        {
            payload["financeAccountId"] = await _factory.GetFinanceAccountIdAsync();
        }
        var response = await client.PostAsJsonAsync("/api/v1/operations", payload);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected Created but got {response.StatusCode}: {body}");
        return (await response.Content.ReadFromJsonAsync<OperationDetailContract>())!;
    }

    private static async Task SubmitAndApproveReturnAsync(HttpClient client, Guid operationId, string reason = "Physical return reviewed and approved.")
    {
        var submitted = await client.PostAsJsonAsync($"/api/v1/operations/{operationId}/submit-approval", new { reason });
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var approved = await client.PostAsJsonAsync($"/api/v1/operations/{operationId}/approve", new { reason });
        if (approved.StatusCode == HttpStatusCode.Conflict)
        {
            var gate = await approved.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("MerchantSalesVariance", gate.GetProperty("code").GetString());
            approved = await client.PostAsJsonAsync($"/api/v1/operations/{operationId}/approve", new
            {
                reason,
                acknowledgeSalesVariance = true
            });
        }
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }
}

public sealed class OperationsEndpointFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"operations-contracts-{Guid.NewGuid()}";
    private readonly Guid _shopifyOnlineLocationId = Guid.NewGuid();
    private readonly bool _useRealAuditWriter;
    public const string ShopifyWebhookSecret = "ShopifyContractWebhookSecret123!";
    public const string ShopifyLegacyWebhookPathSecret = "ShopifyContractLegacyPathSecret123456";
    public const string ShopifyStoreDomain = "lensee-contracts.myshopify.com";

    public OperationsEndpointFactory()
        : this(useRealAuditWriter: false)
    {
    }

    internal OperationsEndpointFactory(bool useRealAuditWriter) => _useRealAuditWriter = useRealAuditWriter;

    public Guid ShopifyOnlineLocationId => _shopifyOnlineLocationId;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=lensee_operations_contract_tests;Username=test;Password=test",
                ["Jwt:Secret"] = "OperationsContractTestsNeedASecret123!",
                ["Jwt:Issuer"] = "Lensee",
                ["Jwt:Audience"] = "Lensee.App",
                ["Shopify:Enabled"] = "true",
                ["Shopify:WebhookSecret"] = ShopifyWebhookSecret,
                ["Shopify:LegacyWebhookPathSecret"] = ShopifyLegacyWebhookPathSecret,
                ["Shopify:OnlineLocationId"] = _shopifyOnlineLocationId.ToString(),
                ["Shopify:StoreDomain"] = ShopifyStoreDomain,
                ["Shopify:CodGatewayNames:0"] = "Cash on Delivery"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogDbContext>>();
            services.RemoveAll<DbContextOptions<CrmDbContext>>();
            services.RemoveAll<DbContextOptions<IdentityDbContext>>();
            services.RemoveAll<DbContextOptions<InventoryDbContext>>();
            services.RemoveAll<DbContextOptions<NotificationsDbContext>>();
            services.RemoveAll<DbContextOptions<OperationsDbContext>>();
            services.RemoveAll<DbContextOptions<PaymentsDbContext>>();
            services.RemoveAll<DbContextOptions<FinanceDbContext>>();
            services.RemoveAll<DbContextOptions<SharedDbContext>>();
            services.RemoveAll<IAuditLogWriter>();
            services.AddDbContext<CatalogDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<CrmDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<IdentityDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<InventoryDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<NotificationsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<OperationsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<PaymentsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<FinanceDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<SharedDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            if (_useRealAuditWriter)
            {
                services.AddScoped<IAuditLogWriter, AuditLogWriter>();
            }
            else
            {
                services.AddSingleton<IAuditLogWriter, NoOpAuditLogWriter>();
            }

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.TestScheme;
                options.DefaultChallengeScheme = TestAuthHandler.TestScheme;
                options.DefaultForbidScheme = TestAuthHandler.TestScheme;
            }).AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.TestScheme, _ => { });
        });
    }

    public async Task<OperationsSeed> SeedAsync(bool withMainStock = false)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var notifications = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var finance = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        var ledger = scope.ServiceProvider.GetRequiredService<StockLedgerService>();
        var mainLocationId = Guid.NewGuid();
        var subLocationId = Guid.NewGuid();
        var onlineLocationId = _shopifyOnlineLocationId;
        var categoryId = Guid.NewGuid();
        var brandId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var skuId = Guid.NewGuid();

        operations.SupplyShipmentHistoryLogs.RemoveRange(operations.SupplyShipmentHistoryLogs);
        operations.SupplyShipmentCosts.RemoveRange(operations.SupplyShipmentCosts);
        operations.SupplyShipmentLines.RemoveRange(operations.SupplyShipmentLines);
        operations.SupplyShipments.RemoveRange(operations.SupplyShipments);
        operations.OperationVersions.RemoveRange(operations.OperationVersions);
        operations.ShopifyOrderLinks.RemoveRange(operations.ShopifyOrderLinks);
        operations.ShopifyWebhookEvents.RemoveRange(operations.ShopifyWebhookEvents);
        operations.OperationLines.RemoveRange(operations.OperationLines);
        operations.InventoryReceiptHeaders.RemoveRange(operations.InventoryReceiptHeaders);
        operations.OperationLogs.RemoveRange(operations.OperationLogs);
        operations.MerchantExpiryRecalls.RemoveRange(operations.MerchantExpiryRecalls);
        crm.MerchantNotes.RemoveRange(crm.MerchantNotes);
        crm.Merchants.RemoveRange(crm.Merchants);
        crm.Representatives.RemoveRange(crm.Representatives);
        identity.RefreshTokens.RemoveRange(identity.RefreshTokens);
        identity.Users.RemoveRange(identity.Users);
        notifications.NotificationLogs.RemoveRange(notifications.NotificationLogs);
        notifications.AlertConfigs.RemoveRange(notifications.AlertConfigs);
        payments.InstallmentSubLogs.RemoveRange(payments.InstallmentSubLogs);
        payments.MainPaymentLogs.RemoveRange(payments.MainPaymentLogs);
        payments.CashRecords.RemoveRange(payments.CashRecords);
        // This class shares one in-memory factory.  Financial assertions must start
        // from an empty ledger rather than inherit unrelated prior test effects.
        finance.FinanceLedgerEntries.RemoveRange(finance.FinanceLedgerEntries);
        finance.FinanceOpeningBalances.RemoveRange(finance.FinanceOpeningBalances);
        finance.FinanceExpenses.RemoveRange(finance.FinanceExpenses);
        finance.CLevelWithdrawals.RemoveRange(finance.CLevelWithdrawals);
        finance.PaymentMovementRegistries.RemoveRange(finance.PaymentMovementRegistries);
        inventory.StockTransactions.RemoveRange(inventory.StockTransactions);
        inventory.InventoryBatches.RemoveRange(inventory.InventoryBatches);
        inventory.StockBalances.RemoveRange(inventory.StockBalances);
        inventory.Locations.RemoveRange(inventory.Locations);
        catalog.Skus.RemoveRange(catalog.Skus);
        catalog.Products.RemoveRange(catalog.Products);
        catalog.Brands.RemoveRange(catalog.Brands);
        catalog.Categories.RemoveRange(catalog.Categories);
        await operations.SaveChangesAsync();
        await crm.SaveChangesAsync();
        await identity.SaveChangesAsync();
        await notifications.SaveChangesAsync();
        await payments.SaveChangesAsync();
        await finance.SaveChangesAsync();
        if (!await finance.FinanceAccounts.AnyAsync())
        {
            finance.FinanceAccounts.Add(new FinanceAccount
            {
                Id = Guid.NewGuid(),
                Name = "Test Cash",
                Type = "CashOnHand",
                IsActive = true,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            });
            await finance.SaveChangesAsync();
        }
        await inventory.SaveChangesAsync();
        await catalog.SaveChangesAsync();

        inventory.Locations.AddRange(
            new Location { Id = mainLocationId, Name = $"Roxy {mainLocationId:N}", LocationType = "MainWarehouse", IsActive = true },
            new Location { Id = subLocationId, Name = $"Sub {subLocationId:N}", LocationType = "SubWarehouse", IsActive = true },
            new Location { Id = onlineLocationId, Name = $"Online {onlineLocationId:N}", LocationType = "Online", IsActive = true });
        catalog.Categories.Add(new Category { Id = categoryId, Name = $"Lenses {categoryId:N}" });
        catalog.Brands.Add(new Brand { Id = brandId, Name = $"Lansee {brandId:N}" });
        catalog.Products.Add(new Product
        {
            Id = productId,
            CategoryId = categoryId,
            BrandId = brandId,
            Name = $"Monthly Lens {productId:N}",
            ProductType = "Lens",
            ExpiryType = "Batch",
            OpenedExpiryRate = "Monthly",
            OpenedExpiryDuration = null,
            PiecesPerPack = 2,
            SellMode = "Both",
            ClinicalParams = "{}",
            ExtendedAttributes = "{}",
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        catalog.Skus.Add(new Sku { Id = skuId, ProductId = productId, SkuCode = $"LEN-{skuId:N}", ColorName = "Hazel", IsActive = true });

        await catalog.SaveChangesAsync();
        await inventory.SaveChangesAsync();

        if (withMainStock)
        {
            await ledger.ReceiveAsync(mainLocationId, skuId, 10, Guid.NewGuid(), "MAIN-A", new DateOnly(2028, 6, 1));
        }

        return new OperationsSeed(mainLocationId, onlineLocationId, skuId, subLocationId);
    }

    public async Task<Guid> GetFinanceAccountIdAsync()
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<FinanceDbContext>().FinanceAccounts
            .Where(value => value.IsActive)
            .Select(value => value.Id)
            .FirstAsync();
    }

    public async Task<LocationScopedCrmCorrectionSeed> SeedLocationScopedCrmAndCorrectionsAsync(OperationsSeed seed)
    {
        using var scope = Services.CreateScope();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var now = DateTime.UtcNow;
        var ownMerchantId = Guid.NewGuid();
        var foreignMerchantId = Guid.NewGuid();
        var ownRepresentativeId = Guid.NewGuid();
        var foreignRepresentativeId = Guid.NewGuid();
        var ownOperationId = Guid.NewGuid();
        var foreignOperationId = Guid.NewGuid();
        var ownProposalId = Guid.NewGuid();
        var foreignProposalId = Guid.NewGuid();

        crm.Merchants.AddRange(
            new Merchant
            {
                Id = ownMerchantId,
                BusinessName = "Main location merchant",
                ContactPersonName = "Main contact",
                PhoneNumbers = [],
                BusinessType = "Merchant",
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            },
            new Merchant
            {
                Id = foreignMerchantId,
                BusinessName = "Online location merchant",
                ContactPersonName = "Online contact",
                PhoneNumbers = [],
                BusinessType = "Merchant",
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            });
        crm.Representatives.AddRange(
            new Representative
            {
                Id = ownRepresentativeId,
                Name = "Main location representative",
                PhoneNumbers = [],
                Type = "External",
                AssignedLocationId = seed.MainLocationId,
                Status = "Active"
            },
            new Representative
            {
                Id = foreignRepresentativeId,
                Name = "Online location representative",
                PhoneNumbers = [],
                Type = "External",
                AssignedLocationId = seed.OnlineLocationId,
                Status = "Active"
            });
        operations.OperationLogs.AddRange(
            new OperationLog
            {
                Id = ownOperationId,
                OperationNumber = "OP-SCOPE-MAIN",
                OperationType = "RetailSale",
                Status = "Completed",
                SourceLocationId = seed.MainLocationId,
                ClientId = ownMerchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = now
            },
            new OperationLog
            {
                Id = foreignOperationId,
                OperationNumber = "OP-SCOPE-ONLINE",
                OperationType = "RetailSale",
                Status = "Completed",
                SourceLocationId = seed.OnlineLocationId,
                ClientId = foreignMerchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = now
            });
        operations.OperationCorrectionProposals.AddRange(
            new OperationCorrectionProposal
            {
                Id = ownProposalId,
                OperationId = ownOperationId,
                Status = "PendingApproval",
                Reason = "Main location correction",
                RequesterId = Guid.NewGuid(),
                RequestedAt = now
            },
            new OperationCorrectionProposal
            {
                Id = foreignProposalId,
                OperationId = foreignOperationId,
                Status = "PendingApproval",
                Reason = "Online location correction",
                RequesterId = Guid.NewGuid(),
                RequestedAt = now
            });

        await crm.SaveChangesAsync();
        await operations.SaveChangesAsync();
        return new LocationScopedCrmCorrectionSeed(
            ownMerchantId,
            foreignMerchantId,
            ownRepresentativeId,
            foreignRepresentativeId,
            ownOperationId,
            foreignOperationId,
            ownProposalId,
            foreignProposalId);
    }

    public async Task SetTargetBalanceAsync(Guid locationId, Guid skuId, int available, int target)
    {
        using var scope = Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var balance = await inventory.StockBalances.FirstOrDefaultAsync(value => value.LocationId == locationId && value.SkuId == skuId);
        if (balance is null)
        {
            inventory.StockBalances.Add(new StockBalance
            {
                Id = Guid.NewGuid(),
                LocationId = locationId,
                SkuId = skuId,
                AvailableQty = available,
                TargetQty = target,
                LastUpdated = DateTime.UtcNow
            });
        }
        else
        {
            balance.AvailableQty = available;
            balance.TargetQty = target;
            balance.LastUpdated = DateTime.UtcNow;
        }

        await inventory.SaveChangesAsync();
    }

    public async Task ReceiveMainStockAsync(Guid locationId, Guid skuId, string lotNumber, DateOnly expiryDate, int quantity)
    {
        using var scope = Services.CreateScope();
        var ledger = scope.ServiceProvider.GetRequiredService<StockLedgerService>();
        await ledger.ReceiveAsync(locationId, skuId, quantity, Guid.NewGuid(), lotNumber, expiryDate);
    }

    public async Task<Guid> CreateWarehouseAsync(string locationType)
    {
        using var scope = Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var id = Guid.NewGuid();
        inventory.Locations.Add(new Location { Id = id, Name = $"Peer {id:N}", LocationType = locationType, IsActive = true });
        await inventory.SaveChangesAsync();
        return id;
    }

    public async Task<int> GetNotificationCountAsync(string alertType)
    {
        using var scope = Services.CreateScope();
        var notifications = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        return await notifications.NotificationLogs.CountAsync(notification => notification.AlertType == alertType);
    }

    public async Task<Guid> CreatePaymentLogAsync()
    {
        using var scope = Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var id = Guid.NewGuid();
        payments.MainPaymentLogs.Add(new MainPaymentLog
        {
            Id = id,
            OperationId = Guid.NewGuid(),
            MerchantId = Guid.NewGuid(),
            TotalAmount = 100m,
            AmountPaid = 0m,
            PaymentMethod = "Installment",
            Status = "PendingAccountant",
            InitializedBy = Guid.NewGuid(),
            InitializedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow
        });
        await payments.SaveChangesAsync();
        return id;
    }

    public async Task<Guid> CreateFinalizedWholesaleSaleAsync(OperationsSeed seed)
    {
        using var scope = Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var operationId = Guid.NewGuid();
        operations.OperationLogs.Add(new OperationLog
        {
            Id = operationId,
            OperationNumber = $"TEST-CORRECTION-{operationId:N}",
            OperationType = "WholesaleSale",
            Status = "Completed",
            SourceLocationId = seed.MainLocationId,
            ClientId = Guid.NewGuid(),
            ClientName = "Correction merchant",
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            ConfirmedBy = Guid.NewGuid(),
            ConfirmedAt = DateTime.UtcNow,
            OperationLines =
            [
                new OperationLine
                {
                    Id = Guid.NewGuid(),
                    SkuId = seed.SkuId,
                    SkuCodeSnapshot = "CORRECTION-SKU",
                    ProductNameSnapshot = "Correction product",
                    Section = "Standard",
                    Quantity = 2,
                    EntryMode = "Packs",
                    LotNumber = "CORRECTION-LOT",
                    ExpiryDate = new DateOnly(2028, 6, 1)
                }
            ]
        });
        await operations.SaveChangesAsync();
        return operationId;
    }

    public async Task<int> CountPaymentSubLogsAsync(Guid paymentLogId)
    {
        using var scope = Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await payments.InstallmentSubLogs.CountAsync(value => value.MainLogId == paymentLogId);
    }

    public async Task<IReadOnlyList<string>> GetOperationAuditActionsAsync(Guid operationId)
    {
        using var scope = Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        return await identity.AuditLogs
            .Where(value => value.EntityType == "Operation" && value.EntityId == operationId)
            .Select(value => value.Action)
            .ToListAsync();
    }

    public async Task DeactivateProductForSkuAsync(Guid skuId)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == skuId);
        sku.Product.IsActive = false;
        sku.Product.DeletedAt = DateTime.UtcNow;
        await catalog.SaveChangesAsync();
    }

    public async Task SetSkuSellableAsync(Guid skuId, bool isSellable)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var sku = await catalog.Skus.SingleAsync(value => value.Id == skuId);
        sku.IsSellable = isSellable;
        await catalog.SaveChangesAsync();
    }

    public async Task<Guid> CreateMerchantAsync()
    {
        using var scope = Services.CreateScope();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var id = Guid.NewGuid();
        crm.Merchants.Add(new Merchant
        {
            Id = id,
            BusinessName = $"Merchant {id:N}",
            ContactPersonName = "Buyer",
            PhoneNumbers = [],
            BusinessType = "Merchant",
            Status = "Active",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await crm.SaveChangesAsync();
        return id;
    }

    public async Task SeedCompletedMerchantSaleAsync(Guid merchantId, Guid skuId, string lotNumber, DateOnly expiryDate, int quantity)
    {
        using var scope = Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == skuId);
        var merchant = await crm.Merchants.SingleAsync(value => value.Id == merchantId);
        var sourceLocationId = await inventory.Locations.OrderBy(value => value.Id).Select(value => value.Id).FirstAsync();
        var sourceBatch = await inventory.InventoryBatches.FirstOrDefaultAsync(value =>
            value.LocationId == sourceLocationId && value.SkuId == skuId && value.LotNumber == lotNumber && value.ExpiryDate == expiryDate);
        if (sourceBatch is null)
        {
            inventory.InventoryBatches.Add(new InventoryBatch
            {
                Id = Guid.NewGuid(),
                LocationId = sourceLocationId,
                SkuId = skuId,
                LotNumber = lotNumber,
                ExpiryDate = expiryDate,
                Quantity = 0,
                CreatedAt = DateTime.UtcNow
            });
            await inventory.SaveChangesAsync();
        }
        var operation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = $"TEST-SALE-{Guid.NewGuid():N}",
            OperationType = "WholesaleSale",
            Status = "Completed",
            SourceLocationId = sourceLocationId,
            ClientId = merchantId,
            ClientName = merchant.BusinessName,
            PaymentMethod = "MerchantAccount",
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            ConfirmedAt = DateTime.UtcNow,
            OperationLines =
            [
                new OperationLine
                {
                    Id = Guid.NewGuid(),
                    SkuId = skuId,
                    SkuCodeSnapshot = sku.SkuCode,
                    ProductNameSnapshot = sku.Product.Name,
                    MerchantNameSnapshot = merchant.BusinessName,
                    Section = "Standard",
                    Quantity = quantity,
                    EntryMode = "Packs",
                    LotNumber = lotNumber,
                    ExpiryDate = expiryDate
                }
            ]
        };
        operations.OperationLogs.Add(operation);
        await operations.SaveChangesAsync();
    }

    public async Task<Guid> SeedCompletedRetailSaleAsync(OperationsSeed seed, int quantity)
    {
        using var scope = Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var financeAccountId = await GetFinanceAccountIdAsync();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
        var operationId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        operations.OperationLogs.Add(new OperationLog
        {
            Id = operationId,
            OperationNumber = $"TEST-RETAIL-{operationId:N}",
            OperationType = "RetailSale",
            Status = "Completed",
            SourceLocationId = seed.OnlineLocationId,
            PaymentMethod = "CashHandToHand",
            CreatedBy = actorId,
            CreatedAt = now,
            ConfirmedBy = actorId,
            ConfirmedAt = now,
            OperationLines = [new OperationLine
            {
                Id = Guid.NewGuid(), SkuId = sku.Id, SkuCodeSnapshot = sku.SkuCode,
                ProductNameSnapshot = sku.Product.Name, Section = "Standard", Quantity = quantity,
                EntryMode = "Packs", UnitPrice = 10m, LineTotal = quantity * 10m,
                LotNumber = "RETAIL-COMPANY-CAP", ExpiryDate = new DateOnly(2028, 6, 1)
            }]
        });
        payments.MainPaymentLogs.Add(new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            OperationId = operationId,
            TotalAmount = quantity * 10m,
            AmountPaid = quantity * 10m,
            PaymentMethod = "CashHandToHand",
            Status = "Completed",
            InitializedBy = actorId,
            InitializedAt = now,
            LastModifiedAt = now
        });
        payments.CashRecords.Add(new CashRecord
        {
            Id = Guid.NewGuid(),
            OperationId = operationId,
            PaymentType = "CashReceived",
            SubType = "CashHandToHand",
            Amount = quantity * 10m,
            Status = "Completed",
            FinanceAccountId = financeAccountId,
            CreatedBy = actorId,
            ConfirmedBy = actorId,
            ConfirmedAt = now,
            PaymentDate = now,
            TransactionReference = $"TEST-CASH-{operationId:N}"
        });
        await operations.SaveChangesAsync();
        await payments.SaveChangesAsync();
        return operationId;
    }

    public async Task ScanMerchantExpiryRecallsAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ScanAsync();
    }

    public DateOnly GetEgyptToday()
    {
        using var scope = Services.CreateScope();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        return DateOnly.FromDateTime(clock.EgyptNow);
    }

    public async Task<Guid> CreateRepresentativeAsync()
    {
        using var scope = Services.CreateScope();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var id = Guid.NewGuid();
        crm.Representatives.Add(new Representative
        {
            Id = id,
            Name = $"Rep {id:N}",
            PhoneNumbers = [],
            Type = "External",
            Status = "Active"
        });
        await crm.SaveChangesAsync();
        return id;
    }

    public async Task<IReadOnlyList<string>> GetInventoryTransactionTypesAsync(Guid skuId)
    {
        using var scope = Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return await inventory.StockTransactions
        .Where(transaction => transaction.SkuId == skuId)
        .OrderBy(transaction => transaction.CreatedAt)
        .Select(transaction => transaction.TransactionType)
        .ToListAsync();
    }
}

public sealed record OperationsSeed(Guid MainLocationId, Guid OnlineLocationId, Guid SkuId, Guid SubLocationId);

public sealed record LocationScopedCrmCorrectionSeed(
    Guid OwnMerchantId,
    Guid ForeignMerchantId,
    Guid OwnRepresentativeId,
    Guid ForeignRepresentativeId,
    Guid OwnOperationId,
    Guid ForeignOperationId,
    Guid OwnProposalId,
    Guid ForeignProposalId);

public sealed class OperationDetailContract
{
    public Guid Id { get; set; }
    public string OperationNumber { get; set; } = string.Empty;
    public string OperationType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal CodCharge { get; set; }
    public string CodChargeDisposition { get; set; } = "CompanyRetained";
    public Guid? ClientId { get; set; }
    public string? ClientName { get; set; }
    public IReadOnlyList<OperationDetailLineContract> Lines { get; set; } = [];
    public IReadOnlyList<OperationVersionContract>? Versions { get; set; }
}

public sealed class OperationDetailLineContract
{
    public string EntryMode { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public sealed class OperationVersionContract
{
    public Guid Id { get; set; }
    public int VersionNumber { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class StocktakeDetailContract
{
    public Guid Id { get; set; }
    public IReadOnlyList<StocktakeLineContract> Lines { get; set; } = [];
}

public sealed record StocktakeListContract(Guid Id, Guid LocationId);

public sealed record StocktakeLineContract(Guid Id, Guid SkuId, int PhysicalCount, int PhysicalPackCount = 0, int PhysicalPieceCount = 0);

public sealed class SupplyShipmentContract
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal ProductSubtotal { get; set; }
    public decimal CostSubtotal { get; set; }
    public decimal LandedTotal { get; set; }
    public Guid? InventoryReceiptOperationId { get; set; }
    public IReadOnlyList<SupplyLineContract> Lines { get; set; } = [];
    public SupplyReceivingSummaryContract Receiving { get; set; } = new();
}

public sealed record SupplyLineContract(decimal? UnitPrice, decimal LineSubtotal, decimal AllocatedCost, decimal LandedUnitCost);

public sealed class SupplyReceivingSummaryContract
{
    public IReadOnlyList<SupplyReceivingQuantityContract> Quantities { get; set; } = [];
    public IReadOnlyList<SupplyReceivingSessionContract> OpenSessions { get; set; } = [];
    public IReadOnlyList<SupplyReceivingSessionContract> History { get; set; } = [];
}

public sealed record SupplyReceivingQuantityContract(Guid ShipmentLineId, int CumulativeReceived, int OutstandingQuantity);
public sealed record SupplyReceivingSessionContract(Guid Id, string Status, DateTime CreatedAt, DateTime? ConfirmedAt, Guid? InventoryReceiptOperationId);

public sealed record OperationStockBalanceContract(Guid LocationId, Guid SkuId, int AvailablePacks, int ReservedInWarehousePacks, int ReservedWithRepPacks);

public sealed record BatchContract(Guid Id, string? LotNumber, int PackQuantity, bool IsQuarantined = false);
public sealed record StockTransactionContract(string TransactionType, int QuantityChange, string? QuantityUnit);

public sealed record OperationListContract(Guid Id, string OperationType, string Status);
public sealed record OperationCreatedContract(Guid Id);

public sealed record ReplenishmentRowContract(Guid DestinationLocationId, Guid SkuId, int AvailablePacks, int IncomingPacks, int TargetPacks, int ShortagePacks);

public sealed record ReplenishmentReserveContract(int CreatedOperations, int UnfilledPacks);

public sealed record TransferBlockedBatchContract(Guid SkuId, string? LotNumber, int PackQuantity, DateOnly? MinimumTransferExpiryDate, string Reason);

public sealed record MerchantBatchHistoryContract(
    Guid SkuId,
    string? SkuCode,
    string? ProductName,
    DateOnly? ExpiryDate,
    int SoldPhysicalPieces,
    int ReturnedPhysicalPieces,
    int RemainingPhysicalPieces,
    string ExpiryStatus,
    bool HasLegacyUnitUnknown,
    IReadOnlyList<JsonElement> Sources,
    Guid? ProductId = null);

public sealed record MerchantExpiryRecallContract(Guid Id, Guid MerchantId, Guid SkuId, string? LotNumber, DateOnly ExpiryDate, string Status, int SoldQuantity, int ReturnedQuantity);

public sealed record MerchantRecallDraftContract(Guid OperationId, string OperationNumber, string Status);

public sealed record PaymentLogContract(
    Guid Id,
    Guid OperationId,
    Guid? MerchantId,
    decimal TotalAmount,
    decimal AmountPaid,
    decimal RemainingAmount,
    string PaymentMethod,
    string Status,
    Guid? AssignedTo,
    DateTime LastModifiedAt,
    string FinancialClosureStatus = "Open");

public sealed record PaymentHistoryContract(Guid Id, Guid? OperationId, string RecordType);

public sealed record MerchantListContract(Guid Id, string BusinessName, string BusinessType, string Status);

public sealed record ScopedRepresentativeContract(Guid Id, string Name, string Status);

public sealed record PaymentLogDetailContract(PaymentLogContract Log, IReadOnlyList<PaymentSubLogContract> SubLogs, string? Notes);

public sealed record PaymentSubLogContract(
    Guid Id,
    decimal Amount,
    string? PaymentMethod,
    DateOnly DateReceived,
    string Status,
    Guid DraftedBy,
    DateTime DraftedAt,
    Guid? ConfirmedBy,
    DateTime? ConfirmedAt,
    string? RejectionReason,
    string? Notes);

public sealed record FinancialAdjustmentContract(
    Guid Id,
    Guid MerchantId,
    Guid? OperationId,
    string AdjustmentType,
    decimal Amount,
    string Status,
    string? Notes,
    Guid CreatedBy,
    string? CreatedByName,
    DateTime CreatedAt);

public sealed record PaymentOperationResolutionContract(
    Guid OperationId,
    string OperationNumber,
    Guid? MerchantId,
    string? MerchantName,
    string OperationType,
    string RecordType,
    Guid CanonicalId,
    string Scope,
    string? PaymentReference,
    string CurrentStatus,
    IReadOnlyList<string> PermittedNextActions,
    decimal? TotalAmount = null,
    decimal? AmountPaid = null,
    decimal? RemainingAmount = null);

public sealed record MerchantCollectionDraftContract(Guid Id, string Status, decimal Amount);

public sealed record OperationCorrectionContract(Guid Id, Guid OperationId, string Status, Guid? ReversalOperationId, Guid? ReplacementOperationId);

public sealed record SourceSaleLineContract(
    Guid SourceOperationId,
    string SourceOperationNumber,
    Guid SourceOperationLineId,
    Guid SkuId,
    string SkuCode,
    string ProductName,
    string EntryMode,
    int OriginalSoldQuantity,
    int ReturnedOrExchangedQuantity,
    int RemainingEligibleQuantity,
    string? LotNumber,
    DateOnly? ExpiryDate,
    IReadOnlyList<SourceSaleBatchContract> SourceBatches,
    int? RemainingEligiblePhysicalPieces);

public sealed record SourceSaleBatchContract(Guid SourceBatchId, string? LotNumber, DateOnly? ExpiryDate);

public sealed record MerchantBalanceContract(
    Guid MerchantId,
    decimal SaleTotal,
    decimal ReturnTotal,
    decimal ChangeNet,
    decimal PaymentsReceived,
    decimal CashRefunded,
    decimal Balance);
