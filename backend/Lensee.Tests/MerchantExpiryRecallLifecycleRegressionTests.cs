using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Operations.Data;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lensee.Tests;

public sealed class MerchantExpiryRecallLifecycleRegressionTests : IClassFixture<OperationsEndpointFactory>
{
    private readonly OperationsEndpointFactory _factory;

    public MerchantExpiryRecallLifecycleRegressionTests(OperationsEndpointFactory factory) => _factory = factory;

    [Fact]
    public async Task UnlinkedDifferentLotDoesNotCreditTheSaleBucket()
    {
        var seed = await _factory.SeedAsync();
        var merchant = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchant, seed.SkuId, "", expiry, 6);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var operation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = $"TEST-UNLINKED-{Guid.NewGuid():N}",
            OperationType = "Return",
            Status = "Confirmed",
            ClientId = merchant,
            SourceLocationId = seed.MainLocationId,
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            ConfirmedAt = DateTime.UtcNow,
            OperationLines = [ReturnLine(seed.SkuId, "TEST-SKU", "OTHER-LOT", expiry, 3)]
        };
        db.OperationLogs.Add(operation);
        await db.SaveChangesAsync();
        var history = await scope.ServiceProvider.GetRequiredService<MerchantBatchHistoryService>().LoadAsync(merchant);
        Assert.Equal(0, Assert.Single(history.Where(row => row.SoldPhysicalPieces == 6)).ReturnedPhysicalPieces);
        Assert.Equal(3, Assert.Single(history.Where(row => row.Key.LotNumber == "OTHER-LOT")).ReturnedPhysicalPieces);
    }

    [Fact]
    public async Task PhysicalBatchLotDoesNotLoseReturnAgainstUniqueUnlottedSale()
    {
        var seed = await _factory.SeedAsync();
        var merchant = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchant, seed.SkuId, "", expiry, 6);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();
        Guid recallId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            recallId = await db.MerchantExpiryRecalls.Where(r => r.MerchantId == merchant).Select(r => r.Id).SingleAsync();
            var operation = new OperationLog
            {
                Id = Guid.NewGuid(),
                OperationNumber = $"TEST-LOT-{Guid.NewGuid():N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchant,
                MerchantExpiryRecallId = recallId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [ReturnLine(seed.SkuId, "TEST-SKU", "PHYSICAL-BATCH", expiry, 3)]
            };
            db.OperationLogs.Add(operation);
            var sale = await db.OperationLines.Where(line => line.SkuId == seed.SkuId &&
                line.Operation.ClientId == merchant && line.Operation.OperationType == "WholesaleSale")
                .Select(line => new { line.Id, line.OperationId }).SingleAsync();
            db.OperationLineSourceAllocations.Add(new OperationLineSourceAllocation
            {
                Id = Guid.NewGuid(),
                TargetOperationLineId = operation.OperationLines.Single().Id,
                SourceOperationLineId = sale.Id,
                SourceOperationId = sale.OperationId,
                SkuId = seed.SkuId,
                EntryMode = "Pieces",
                Quantity = 3,
                LotNumber = "PHYSICAL-BATCH",
                ExpiryDate = expiry,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ApplyConfirmedReturnAsync(operation);
            await db.SaveChangesAsync();
            Assert.Equal(3, (await db.MerchantExpiryRecalls.SingleAsync(r => r.Id == recallId)).ReturnedQuantity);
        }
        await _factory.ScanMerchantExpiryRecallsAsync();
        using var verify = _factory.Services.CreateScope();
        var service = verify.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>();
        var recall = await verify.ServiceProvider.GetRequiredService<OperationsDbContext>()
            .MerchantExpiryRecalls.SingleAsync(r => r.Id == recallId);
        Assert.Equal(3, recall.ReturnedQuantity);
        await service.RecordNoStockAsync(recallId, "Verified remainder", Guid.NewGuid());
        Assert.Equal(3, recall.ReturnedQuantity);
    }

    [Fact]
    public async Task GroupCompletionKeepsEachLegacyChildSaleBaselineForSameLotReopen()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        Guid secondSkuId;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var productId = await catalog.Skus.Where(value => value.Id == seed.SkuId).Select(value => value.ProductId).SingleAsync();
            secondSkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku { Id = secondSkuId, ProductId = productId, SkuCode = $"LEN-{secondSkuId:N}", ColorName = "Blue", IsActive = true });
            await catalog.SaveChangesAsync();
        }

        const string lot = "LEGACY-GROUP-LOT";
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, lot, expiry, 5);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, secondSkuId, lot, expiry, 5);
        await SetSalePieceSnapshotsAsync(seed.SkuId, secondSkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();

        Guid firstRecallId;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            firstRecallId = await operations.MerchantExpiryRecalls.Where(value => value.MerchantId == merchantId && value.SkuId == seed.SkuId)
                .Select(value => value.Id).SingleAsync();
            var returnId = Guid.NewGuid();
            var returnOperation = new OperationLog
            {
                Id = returnId,
                OperationNumber = $"TEST-GROUP-CLOSE-{returnId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                MerchantExpiryRecallId = firstRecallId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines =
                [
                    ReturnLine(seed.SkuId, "TEST-SKU-A", lot, expiry, 5),
                    ReturnLine(secondSkuId, "TEST-SKU-B", lot, expiry, 5)
                ]
            };
            operations.OperationLogs.Add(returnOperation);
            await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ApplyConfirmedReturnAsync(returnOperation);
            await operations.SaveChangesAsync();

            var resolved = await operations.MerchantExpiryRecalls.Where(value => value.MerchantId == merchantId && value.ExpiryDate == expiry)
                .ToDictionaryAsync(value => value.SkuId, value => new { value.ResolvedSoldQuantity, value.ReturnedQuantity });
            Assert.Equal(5, resolved[seed.SkuId].ResolvedSoldQuantity);
            Assert.Equal(5, resolved[secondSkuId].ResolvedSoldQuantity);
            Assert.Equal(5, resolved[seed.SkuId].ReturnedQuantity);
            Assert.Equal(5, resolved[secondSkuId].ReturnedQuantity);
        }

        await _factory.SeedCompletedMerchantSaleAsync(merchantId, secondSkuId, lot, expiry, 1);
        await SetSalePieceSnapshotsAsync(seed.SkuId, secondSkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var reopened = await verifyOperations.MerchantExpiryRecalls.SingleAsync(value => value.MerchantId == merchantId && value.SkuId == secondSkuId);
        Assert.Equal(MerchantExpiryRecallService.Active, reopened.Status);
        var stillCompleted = await verifyOperations.MerchantExpiryRecalls.SingleAsync(value => value.MerchantId == merchantId && value.SkuId == seed.SkuId);
        Assert.Equal(MerchantExpiryRecallService.Completed, stillCompleted.Status);
    }

    [Fact]
    public async Task ScanPreservesNoStockResolutionWhenLaterReturnsExhaustTheGroup()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-STOCK-RESOLUTION", expiry, 2);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-STOCK-RESOLUTION", expiry, 1);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);

        Guid recallId;
        DateTime resolvedAt;
        DateTime updatedAt;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var recall = await operations.MerchantExpiryRecalls.SingleAsync(value => value.MerchantId == merchantId);
            recallId = recall.Id;
            var result = await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>()
                .RecordNoStockAsync(recallId, "Checked shelf and back room", Guid.NewGuid());
            Assert.Equal(MerchantExpiryRecallService.NoStock, result.Value!.Status);
            Assert.Equal(3, recall.ResolvedSoldQuantity);
            resolvedAt = recall.ResolvedAt!.Value;
            updatedAt = recall.UpdatedAt;

            var returnId = Guid.NewGuid();
            var returnOperation = new OperationLog
            {
                Id = returnId,
                OperationNumber = $"TEST-LATE-RETURN-{returnId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [ReturnLine(seed.SkuId, "TEST-SKU", "NO-STOCK-RESOLUTION", expiry, 3)]
            };
            operations.OperationLogs.Add(returnOperation);
            await operations.SaveChangesAsync();
        }

        await _factory.ScanMerchantExpiryRecallsAsync();

        using var verifyScope = _factory.Services.CreateScope();
        var resolved = await verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>()
            .MerchantExpiryRecalls.SingleAsync(value => value.Id == recallId);
        Assert.Equal(MerchantExpiryRecallService.NoStock, resolved.Status);
        Assert.StartsWith("Checked shelf and back room", resolved.ResolutionNote);
        Assert.Equal(resolvedAt, resolved.ResolvedAt);
        Assert.Equal(updatedAt, resolved.UpdatedAt);
    }

    [Fact]
    public async Task ReopeningAfterNewSalePreservesThePriorNoStockNoteAndApprovalIdentityInHistory()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "REOPEN-NOSTOCK-HISTORY", expiry, 2);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();

        Guid recallId;
        Guid requesterId;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            recallId = await operations.MerchantExpiryRecalls.Where(value => value.MerchantId == merchantId).Select(value => value.Id).SingleAsync();
            requesterId = Guid.NewGuid();
            var request = await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>()
                .RecordNoStockAsync(recallId, "Checked shelf and back room", requesterId, requiresApproval: true);
            Assert.Equal("Pending", request.Value!.NoStockApproval!.Status);
            var approval = await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>()
                .ApproveNoStockAsync(recallId, Guid.NewGuid());
            Assert.Equal(MerchantExpiryRecallService.NoStock, approval.Value!.Status);
        }

        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "REOPEN-NOSTOCK-HISTORY", expiry, 1);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var reopened = await verifyOperations.MerchantExpiryRecalls.SingleAsync(value => value.Id == recallId);
        Assert.Equal(MerchantExpiryRecallService.Active, reopened.Status);
        Assert.Contains("Checked shelf and back room", reopened.ResolutionNote);
        Assert.DoesNotContain(requesterId.ToString(), reopened.ResolutionNote);
        Assert.Null(reopened.NoStockApprovalRequestedBy);
        var grouped = await verifyScope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ListAsync("Active", merchantId);
        Assert.Contains("Checked shelf and back room", Assert.Single(grouped).ResolutionNote);

        var returnedOperation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = $"TEST-REOPEN-COMPLETE-{Guid.NewGuid():N}",
            OperationType = "Return",
            Status = "Confirmed",
            ClientId = merchantId,
            MerchantExpiryRecallId = recallId,
            ConfirmedBy = Guid.NewGuid(),
            SourceLocationId = seed.MainLocationId,
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            ConfirmedAt = DateTime.UtcNow,
            OperationLines = [new OperationLine
            {
                Id = Guid.NewGuid(), SkuId = seed.SkuId, SkuCodeSnapshot = "TEST-REOPEN-SKU", ProductNameSnapshot = "Test product",
                Section = "Standard", Quantity = 3, EntryMode = "Pieces", PiecesPerPackSnapshot = 1,
                LotNumber = "REOPEN-NOSTOCK-HISTORY", ExpiryDate = expiry
            }]
        };
        verifyOperations.OperationLogs.Add(returnedOperation);
        await verifyOperations.SaveChangesAsync();
        await verifyScope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ApplyConfirmedReturnAsync(returnedOperation);
        await verifyOperations.SaveChangesAsync();
        var completed = await verifyOperations.MerchantExpiryRecalls.SingleAsync(value => value.Id == recallId);
        Assert.Equal(MerchantExpiryRecallService.Completed, completed.Status);
        Assert.Contains("Checked shelf and back room", completed.ResolutionNote);
    }

    [Fact]
    public async Task RecallChangeAcceptsReplacementSkuFromAnotherProduct()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CROSS-PRODUCT-RECALL", expiry, 2);
        await SetSalePieceSnapshotsAsync(seed.SkuId, seed.SkuId);
        Guid replacementSkuId;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var recalledProduct = await catalog.Skus.Include(value => value.Product).Where(value => value.Id == seed.SkuId)
                .Select(value => value.Product).SingleAsync();
            var replacementProductId = Guid.NewGuid();
            replacementSkuId = Guid.NewGuid();
            catalog.Products.Add(new Product
            {
                Id = replacementProductId,
                CategoryId = recalledProduct.CategoryId,
                BrandId = recalledProduct.BrandId,
                Name = $"Replacement {replacementProductId:N}",
                ProductType = recalledProduct.ProductType,
                ExpiryType = recalledProduct.ExpiryType,
                PiecesPerPack = recalledProduct.PiecesPerPack,
                SellMode = recalledProduct.SellMode,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            catalog.Skus.Add(new Sku { Id = replacementSkuId, ProductId = replacementProductId, SkuCode = $"REPL-{replacementSkuId:N}", ColorName = "Blue", IsActive = true });
            await catalog.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(Lensee.SharedKernel.Security.LenseeRoles.Admin,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsRead,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!.Where(value => value.ExpiryDate == expiry)).Id;
        var response = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 1 } },
            replacementLines = new[] { new { skuId = replacementSkuId, quantity = 1 } },
            mode = "Change"
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        var draft = await response.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var replacement = await verifyOperations.OperationLines.SingleAsync(value => value.OperationId == draft!.OperationId && value.Section == "ChangeIn");
        Assert.Equal(replacementSkuId, replacement.SkuId);
    }

    [Fact]
    public async Task NoExpirySourceLineDraftsOnlyFromBatchesMatchingTheRecallExpiry()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var recallExpiry = _factory.GetEgyptToday().AddMonths(6);
        var otherExpiry = _factory.GetEgyptToday().AddMonths(12);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "NO-EXPIRY-SOURCE", recallExpiry, 2);

        Guid sourceBatchId;
        Guid otherBatchId;
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var sale = await operations.OperationLogs.Include(value => value.OperationLines)
                .SingleAsync(value => value.OperationNumber.StartsWith("TEST-SALE-") && value.OperationLines.Any(line => line.LotNumber == "NO-EXPIRY-SOURCE"));
            var saleLine = sale.OperationLines.Single();
            saleLine.LotNumber = null;
            saleLine.ExpiryDate = null;
            saleLine.PiecesPerPackSnapshot = 2;
            sourceBatchId = await inventory.InventoryBatches.Where(value => value.SkuId == seed.SkuId && value.LotNumber == "NO-EXPIRY-SOURCE" && value.ExpiryDate == recallExpiry)
                .Select(value => value.Id).SingleAsync();
            otherBatchId = Guid.NewGuid();
            inventory.InventoryBatches.Add(new InventoryBatch
            {
                Id = otherBatchId,
                LocationId = sale.SourceLocationId!.Value,
                SkuId = seed.SkuId,
                LotNumber = "NO-EXPIRY-OTHER",
                ExpiryDate = otherExpiry,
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
                            new { batchId = sourceBatchId, quantity = 1, lotNumber = "NO-EXPIRY-SOURCE", expiryDate = recallExpiry },
                            new { batchId = otherBatchId, quantity = 1, lotNumber = "NO-EXPIRY-OTHER", expiryDate = otherExpiry }
                        } }
                    }
                }),
                Reason = "Seed no-expiry sale allocation",
                EditedBy = Guid.NewGuid(),
                EditedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(Lensee.SharedKernel.Security.LenseeRoles.Admin,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsRead,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallId = Assert.Single(recalls!.Where(value => value.ExpiryDate == recallExpiry)).Id;
        var response = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 2 } },
            mode = "Return"
        });
        var draft = await response.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        var allocation = await verifyOperations.OperationLineSourceAllocations
            .SingleAsync(value => verifyOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft!.OperationId));
        Assert.Equal(sourceBatchId, allocation.SourceBatchId);
        Assert.Equal(recallExpiry, allocation.ExpiryDate);
        Assert.NotEqual(otherBatchId, allocation.SourceBatchId);
    }

    [Fact]
    public async Task ConcurrentScansCreateOnlyOneRecallChildForAnUninitializedGroup()
    {
        var seed = await _factory.SeedAsync();
        var merchantId = await _factory.CreateMerchantAsync();
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "CONCURRENT-FIRST-SCAN", _factory.GetEgyptToday().AddMonths(6), 1);
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().GetConfigAsync();
        }

        async Task ScanAsync()
        {
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MerchantExpiryRecallService>().ScanAsync();
        }
        await Task.WhenAll(ScanAsync(), ScanAsync());

        using var verifyScope = _factory.Services.CreateScope();
        var count = await verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>()
            .MerchantExpiryRecalls.CountAsync(value => value.MerchantId == merchantId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task SequentialExpiryDraftsKeepWildcardLinesOnTheirOriginalBatchAllocation()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiryA = _factory.GetEgyptToday().AddMonths(6);
        var expiryB = _factory.GetEgyptToday().AddMonths(12);
        var batchAId = Guid.NewGuid();
        var batchBId = Guid.NewGuid();
        var saleId = Guid.NewGuid();
        var sourceLineAId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var sourceLineBId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            inventory.InventoryBatches.AddRange(
                new InventoryBatch { Id = batchAId, LocationId = seed.MainLocationId, SkuId = seed.SkuId, LotNumber = "BATCH-A", ExpiryDate = expiryA, Quantity = 0, CreatedAt = DateTime.UtcNow },
                new InventoryBatch { Id = batchBId, LocationId = seed.MainLocationId, SkuId = seed.SkuId, LotNumber = "BATCH-B", ExpiryDate = expiryB, Quantity = 0, CreatedAt = DateTime.UtcNow });
            operations.OperationLogs.Add(new OperationLog
            {
                Id = saleId,
                OperationNumber = $"TEST-WILDCARD-SALE-{saleId:N}",
                OperationType = "WholesaleSale",
                Status = "Completed",
                SourceLocationId = seed.MainLocationId,
                ClientId = merchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines =
                [
                    WildcardPackSaleLine(sourceLineAId, sku, merchantId, 1),
                    WildcardPackSaleLine(sourceLineBId, sku, merchantId, 1)
                ]
            });
            await inventory.SaveChangesAsync();
            await operations.SaveChangesAsync();
            operations.OperationVersions.Add(new OperationVersion
            {
                Id = Guid.NewGuid(),
                OperationId = saleId,
                VersionNumber = 1,
                SnapshotData = JsonSerializer.Serialize(new
                {
                    transferAllocations = new[]
                    {
                        new { skuId = seed.SkuId, allocations = new[]
                        {
                            new { batchId = batchAId, quantity = 1, lotNumber = "BATCH-A", expiryDate = expiryA },
                            new { batchId = batchBId, quantity = 1, lotNumber = "BATCH-B", expiryDate = expiryB }
                        } }
                    }
                }),
                Reason = "Seed wildcard multi-expiry source",
                EditedBy = Guid.NewGuid(),
                EditedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(Lensee.SharedKernel.Security.LenseeRoles.Admin,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsRead,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsWrite);
        var active = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recallA = Assert.Single(active!.Where(value => value.ExpiryDate == expiryA));
        var recallB = Assert.Single(active.Where(value => value.ExpiryDate == expiryB));

        async Task<Guid> CreateAndConfirmAsync(Guid recallId)
        {
            var draftResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recallId}/return-draft", new
            {
                receivingLocationId = seed.MainLocationId,
                lines = new[] { new { skuId = seed.SkuId, quantity = 2 } },
                mode = "Return"
            });
            Assert.Equal(System.Net.HttpStatusCode.Created, draftResponse.StatusCode);
            var draft = await draftResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
            var confirmed = await client.PostAsync($"/api/v1/operations/{draft!.OperationId}/confirm", null);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, confirmed.StatusCode);
            return draft.OperationId;
        }

        var returnAId = await CreateAndConfirmAsync(recallA.Id);
        var returnBId = await CreateAndConfirmAsync(recallB.Id);
        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var allocationA = await verifyOperations.OperationLineSourceAllocations.SingleAsync(value =>
            verifyOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == returnAId));
        var allocationB = await verifyOperations.OperationLineSourceAllocations.SingleAsync(value =>
            verifyOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == returnBId));

        Assert.Equal(sourceLineAId, allocationA.SourceOperationLineId);
        Assert.Equal(batchAId, allocationA.SourceBatchId);
        Assert.Equal(sourceLineBId, allocationB.SourceOperationLineId);
        Assert.Equal(batchBId, allocationB.SourceBatchId);
    }

    [Fact]
    public async Task LegacyBatchHintRemainsWithItsSiblingLineWhenWildcardFallbackIsAmbiguous()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        var batchAId = Guid.NewGuid();
        var batchBId = Guid.NewGuid();
        var saleId = Guid.NewGuid();
        var sourceLineAId = Guid.NewGuid();
        var sourceLineBId = Guid.NewGuid();
        var postedReturnId = Guid.NewGuid();
        var postedReturnLineId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var sku = await catalog.Skus.Include(value => value.Product).SingleAsync(value => value.Id == seed.SkuId);
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            inventory.InventoryBatches.AddRange(
                new InventoryBatch { Id = batchAId, LocationId = seed.MainLocationId, SkuId = seed.SkuId, LotNumber = "AMBIGUOUS-A", ExpiryDate = expiry, Quantity = 0, CreatedAt = DateTime.UtcNow },
                new InventoryBatch { Id = batchBId, LocationId = seed.MainLocationId, SkuId = seed.SkuId, LotNumber = "AMBIGUOUS-B", ExpiryDate = expiry, Quantity = 0, CreatedAt = DateTime.UtcNow });
            operations.OperationLogs.Add(new OperationLog
            {
                Id = saleId,
                OperationNumber = $"TEST-LEGACY-WILDCARD-{saleId:N}",
                OperationType = "WholesaleSale",
                Status = "Completed",
                SourceLocationId = seed.MainLocationId,
                ClientId = merchantId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines =
                [
                    WildcardPackSaleLine(sourceLineAId, sku, merchantId, 1, expiry),
                    WildcardPackSaleLine(sourceLineBId, sku, merchantId, 1, expiry)
                ]
            });
            var postedLine = ReturnLine(seed.SkuId, sku.SkuCode, "AMBIGUOUS-B", expiry, 1);
            postedLine.Id = postedReturnLineId;
            operations.OperationLogs.Add(new OperationLog
            {
                Id = postedReturnId,
                OperationNumber = $"TEST-LEGACY-PRIOR-RETURN-{postedReturnId:N}",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = merchantId,
                SourceLocationId = seed.MainLocationId,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                ConfirmedAt = DateTime.UtcNow,
                OperationLines = [postedLine]
            });
            await inventory.SaveChangesAsync();
            await operations.SaveChangesAsync();
            operations.OperationLineSourceAllocations.Add(new OperationLineSourceAllocation
            {
                Id = Guid.NewGuid(),
                TargetOperationLineId = postedReturnLineId,
                SourceOperationId = saleId,
                SourceOperationLineId = sourceLineBId,
                SkuId = seed.SkuId,
                SourceBatchId = batchBId,
                EntryMode = "Pieces",
                LotNumber = "AMBIGUOUS-B",
                ExpiryDate = expiry,
                Quantity = 1,
                CreatedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(Lensee.SharedKernel.Security.LenseeRoles.Admin,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsRead,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = Assert.Single(recalls!.Where(value => value.ExpiryDate == expiry));
        var draftResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 1 } },
            mode = "Return"
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, draftResponse.StatusCode);
        var draft = await draftResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        var confirmResponse = await client.PostAsync($"/api/v1/operations/{draft!.OperationId}/confirm", null);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, confirmResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var newAllocation = await verifyOperations.OperationLineSourceAllocations.SingleAsync(value =>
            verifyOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft.OperationId));
        Assert.Equal(sourceLineBId, newAllocation.SourceOperationLineId);
        Assert.Equal(batchBId, newAllocation.SourceBatchId);

        var unresolvedSiblingResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 1 } },
            mode = "Return"
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, unresolvedSiblingResponse.StatusCode);
        var unresolvedDraft = await unresolvedSiblingResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using var unresolvedScope = _factory.Services.CreateScope();
        var unresolvedOperations = unresolvedScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Empty(await unresolvedOperations.OperationLineSourceAllocations.Where(value =>
            unresolvedOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == unresolvedDraft!.OperationId)).ToListAsync());
    }

    [Fact]
    public async Task StaleTransferSnapshotDoesNotFallBackToAMatchingLiveBatch()
    {
        var seed = await _factory.SeedAsync(withMainStock: true);
        var merchantId = await _factory.CreateMerchantAsync();
        var expiry = _factory.GetEgyptToday().AddMonths(6);
        await _factory.SeedCompletedMerchantSaleAsync(merchantId, seed.SkuId, "STALE-SNAPSHOT-LOT", expiry, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var sale = await operations.OperationLogs.Include(value => value.OperationLines)
                .SingleAsync(value => value.OperationNumber.StartsWith("TEST-SALE-") && value.OperationLines.Any(line => line.LotNumber == "STALE-SNAPSHOT-LOT"));
            sale.OperationLines.Single().PiecesPerPackSnapshot = 2;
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
                            new { batchId = Guid.NewGuid(), quantity = 1, lotNumber = "STALE-SNAPSHOT-LOT", expiryDate = expiry }
                        } }
                    }
                }),
                Reason = "Seed unresolved transfer snapshot",
                EditedBy = Guid.NewGuid(),
                EditedAt = DateTime.UtcNow
            });
            await operations.SaveChangesAsync();
        }
        await _factory.ScanMerchantExpiryRecallsAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(Lensee.SharedKernel.Security.LenseeRoles.Admin,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsRead,
            Lensee.SharedKernel.Security.LenseePermissions.OperationsWrite);
        var recalls = await client.GetFromJsonAsync<IReadOnlyList<MerchantExpiryRecallContract>>("/api/v1/merchant-expiry-recalls?status=Active");
        var recall = Assert.Single(recalls!.Where(value => value.ExpiryDate == expiry));
        var draftResponse = await client.PostAsJsonAsync($"/api/v1/merchant-expiry-recalls/{recall.Id}/return-draft", new
        {
            receivingLocationId = seed.MainLocationId,
            lines = new[] { new { skuId = seed.SkuId, quantity = 2 } },
            mode = "Return"
        });

        Assert.Equal(System.Net.HttpStatusCode.Created, draftResponse.StatusCode);
        var draft = await draftResponse.Content.ReadFromJsonAsync<MerchantRecallDraftContract>();
        using var verifyScope = _factory.Services.CreateScope();
        var verifyOperations = verifyScope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Empty(await verifyOperations.OperationLineSourceAllocations.Where(value =>
            verifyOperations.OperationLines.Any(line => line.Id == value.TargetOperationLineId && line.OperationId == draft!.OperationId)).ToListAsync());
        var unresolved = await verifyOperations.OperationLines.SingleAsync(value => value.OperationId == draft!.OperationId);
        var savedDraft = await verifyOperations.OperationLogs.SingleAsync(value => value.Id == draft!.OperationId);
        Assert.NotNull(savedDraft.ClientId);
        Assert.Null(savedDraft.PaymentMethod);
        Assert.Equal(unresolved.Quantity, unresolved.NormalQuantity);
        Assert.Equal(0, unresolved.ExceptionQuantity);
        Assert.Contains("source sale allocations were unavailable", unresolved.LineNotes);
    }

    private async Task SetSalePieceSnapshotsAsync(Guid firstSkuId, Guid secondSkuId)
    {
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var saleLines = await operations.OperationLines.Where(value =>
            (value.SkuId == firstSkuId || value.SkuId == secondSkuId) && value.Operation.OperationNumber.StartsWith("TEST-SALE-")).ToListAsync();
        foreach (var line in saleLines) line.PiecesPerPackSnapshot = 1;
        await operations.SaveChangesAsync();
    }

    private static OperationLine ReturnLine(Guid skuId, string skuCode, string lot, DateOnly expiry, int quantity) => new()
    {
        Id = Guid.NewGuid(),
        SkuId = skuId,
        SkuCodeSnapshot = skuCode,
        ProductNameSnapshot = "Recall test product",
        Section = "Standard",
        Quantity = quantity,
        EntryMode = "Pieces",
        PiecesPerPackSnapshot = 1,
        LotNumber = lot,
        ExpiryDate = expiry
    };

    private static OperationLine WildcardPackSaleLine(Guid lineId, Sku sku, Guid merchantId, int quantity, DateOnly? expiryDate = null) => new()
    {
        Id = lineId,
        SkuId = sku.Id,
        SkuCodeSnapshot = sku.SkuCode,
        ProductNameSnapshot = sku.Product.Name,
        MerchantNameSnapshot = merchantId.ToString(),
        Section = "Standard",
        Quantity = quantity,
        EntryMode = "Packs",
        PiecesPerPackSnapshot = 2,
        LotNumber = null,
        ExpiryDate = expiryDate
    };
}
