using Lensee.Host.Infrastructure;
using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lensee.Tests;

public sealed class MerchantBatchHistoryServiceTests
{
    [Fact]
    public async Task MerchantHistoryGroupsLotsBySkuAndExpiryAndFlagsUnknownPackSize()
    {
        var options = new DbContextOptionsBuilder<OperationsDbContext>()
            .UseInMemoryDatabase($"merchant-history-{Guid.NewGuid()}")
            .Options;
        await using var db = new OperationsDbContext(options);
        var merchantId = Guid.NewGuid();
        var skuId = Guid.NewGuid();
        var expiry = new DateOnly(2028, 6, 1);
        db.OperationLogs.AddRange(
            Sale("SALE-1", merchantId, skuId, "LOT-A", expiry, quantity: 2, packSize: 10),
            Sale("SALE-2", merchantId, skuId, "LOT-B", expiry, quantity: 1, packSize: null),
            Return("RETURN-1", merchantId, skuId, "LOT-A", expiry, quantity: 3));
        await db.SaveChangesAsync();

        var rows = await new MerchantBatchHistoryService(db).LoadMerchantHistoryAsync(merchantId);

        var row = Assert.Single(rows);
        Assert.Equal(skuId, row.SkuId);
        Assert.Equal(expiry, row.ExpiryDate);
        Assert.Equal(20, row.SoldPhysicalPieces);
        Assert.Equal(3, row.ReturnedPhysicalPieces);
        Assert.Equal(17, row.RemainingPhysicalPieces);
        Assert.True(row.HasLegacyUnitUnknown);
        Assert.Equal(3, row.Sources.Count);
        Assert.Equal(2, row.Sources.Count(source => source.OperationType.EndsWith("Sale", StringComparison.Ordinal)));
        Assert.Contains(row.Sources, source => source.LotNumber == "LOT-B" && source.PhysicalPieces == 0);
    }

    [Fact]
    public async Task MerchantHistoryFlagsPieceAllocationsThatDoNotMatchTheLineQuantity()
    {
        var options = new DbContextOptionsBuilder<OperationsDbContext>().UseInMemoryDatabase($"merchant-history-mismatch-{Guid.NewGuid()}").Options;
        await using var db = new OperationsDbContext(options);
        var merchantId = Guid.NewGuid();
        var skuId = Guid.NewGuid();
        var expiry = new DateOnly(2028, 6, 1);
        var sale = Sale("SALE-MISMATCH", merchantId, skuId, "LOT-A", expiry, quantity: 5, packSize: null);
        var line = sale.OperationLines.Single();
        line.EntryMode = "Pieces";
        line.PieceAllocations.Add(new OperationLinePieceAllocation
        {
            Id = Guid.NewGuid(),
            OperationLineId = line.Id,
            OpenedPieceLotId = Guid.NewGuid(),
            IssuedPieceQuantity = 3,
            PiecesPerPackSnapshot = 10,
            PieceIssueTransactionId = Guid.NewGuid(),
            LotNumber = "LOT-A",
            ExpiryDate = expiry
        });
        db.OperationLogs.Add(sale);
        await db.SaveChangesAsync();

        var row = Assert.Single(await new MerchantBatchHistoryService(db).LoadMerchantHistoryAsync(merchantId));

        Assert.Equal(0, row.SoldPhysicalPieces);
        Assert.True(row.HasLegacyUnitUnknown);
        Assert.Equal(0, Assert.Single(row.Sources).PhysicalPieces);
    }

    [Fact]
    public async Task MerchantHistoryKeepsEverySourceSaleForSplitReturnAllocations()
    {
        var options = new DbContextOptionsBuilder<OperationsDbContext>().UseInMemoryDatabase($"merchant-history-split-{Guid.NewGuid()}").Options;
        await using var db = new OperationsDbContext(options);
        var merchantId = Guid.NewGuid();
        var skuId = Guid.NewGuid();
        var expiry = new DateOnly(2028, 6, 1);
        var saleOne = Sale("SALE-ONE", merchantId, skuId, "LOT-A", expiry, 1, 10);
        var saleTwo = Sale("SALE-TWO", merchantId, skuId, "LOT-B", expiry, 1, 10);
        var returned = Return("RETURN-SPLIT", merchantId, skuId, "LOT-A", expiry, 3);
        var returnLine = returned.OperationLines.Single();
        returnLine.SourceAllocations.Add(new OperationLineSourceAllocation
        {
            Id = Guid.NewGuid(),
            TargetOperationLineId = returnLine.Id,
            SourceOperationId = saleOne.Id,
            SourceOperationLineId = saleOne.OperationLines.Single().Id,
            SkuId = skuId,
            EntryMode = "Pieces",
            Quantity = 1,
            LotNumber = "LOT-A",
            ExpiryDate = expiry
        });
        returnLine.SourceAllocations.Add(new OperationLineSourceAllocation
        {
            Id = Guid.NewGuid(),
            TargetOperationLineId = returnLine.Id,
            SourceOperationId = saleTwo.Id,
            SourceOperationLineId = saleTwo.OperationLines.Single().Id,
            SkuId = skuId,
            EntryMode = "Pieces",
            Quantity = 2,
            LotNumber = "LOT-B",
            ExpiryDate = expiry
        });
        db.OperationLogs.AddRange(saleOne, saleTwo, returned);
        await db.SaveChangesAsync();

        var row = Assert.Single(await new MerchantBatchHistoryService(db).LoadMerchantHistoryAsync(merchantId));
        var returnSource = Assert.Single(row.Sources.Where(source => source.OperationType == "Return"));

        Assert.Null(returnSource.SourceOperationId);
        Assert.Equal(new[] { saleOne.Id, saleTwo.Id }.OrderBy(id => id), returnSource.SourceOperationIds.OrderBy(id => id));
        Assert.Equal(new[] { "SALE-ONE", "SALE-TWO" }, returnSource.Allocations.Select(value => value.SourceOperationNumber).OrderBy(number => number));
    }

    [Fact]
    public async Task RepeatedExchangesDoNotConsumeReturnAllowanceButRemainInBatchHistory()
    {
        var options = new DbContextOptionsBuilder<OperationsDbContext>()
            .UseInMemoryDatabase($"exchange-entitlement-{Guid.NewGuid()}").Options;
        await using var db = new OperationsDbContext(options);
        var merchant = Guid.NewGuid();
        var sku = Guid.NewGuid();
        var expiry = new DateOnly(2028, 6, 1);
        var first = Return("CHANGE-1", merchant, sku, "LOT-A", expiry, 4);
        first.OperationType = "Change";
        first.OperationLines.Single().Section = "ChangeOut";
        var second = Return("CHANGE-2", merchant, sku, "LOT-A", expiry, 4);
        second.OperationType = "Change";
        second.OperationLines.Single().Section = "ChangeOut";
        foreach (var exchange in new[] { first, second })
        {
            exchange.OperationLines.Add(new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = exchange.Id,
                SkuId = sku,
                ProductNameSnapshot = "Product",
                SkuCodeSnapshot = "SKU",
                Section = "ChangeIn",
                Quantity = 4,
                EntryMode = "Pieces",
                LotNumber = "REPLACEMENT",
                ExpiryDate = expiry.AddMonths(1)
            });
        }
        db.OperationLogs.AddRange(Sale("SALE", merchant, sku, "LOT-A", expiry, 1, 10), first, second,
            Return("RETURN", merchant, sku, "LOT-A", expiry, 3));
        await db.SaveChangesAsync();
        var service = new MerchantBatchHistoryService(db);
        var entitlement = Assert.Single(await service.LoadAsync(merchant, eligibilityOnly: true));
        var physicalHistory = Assert.Single(await service.LoadAsync(merchant));
        Assert.Equal(10, entitlement.SoldPhysicalPieces);
        Assert.Equal(3, entitlement.ReturnedPhysicalPieces);
        Assert.Equal(7, entitlement.RecordedBalancePhysicalPieces);
        Assert.Equal(11, physicalHistory.ReturnedPhysicalPieces);
    }

    private static OperationLog Sale(string number, Guid merchantId, Guid skuId, string lot, DateOnly expiry, int quantity, int? packSize)
    {
        var operation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = number,
            OperationType = "WholesaleSale",
            Status = "Completed",
            ClientId = merchantId,
            CreatedBy = Guid.NewGuid(),
            CreatedAt = new DateTime(2026, 1, 1),
            ConfirmedAt = new DateTime(2026, 1, 1)
        };
        operation.OperationLines.Add(new OperationLine
        {
            Id = Guid.NewGuid(),
            OperationId = operation.Id,
            SkuId = skuId,
            ProductNameSnapshot = "Product",
            SkuCodeSnapshot = "SKU",
            Section = "Main",
            Quantity = quantity,
            EntryMode = "Packs",
            PiecesPerPackSnapshot = packSize,
            LotNumber = lot,
            ExpiryDate = expiry
        });
        return operation;
    }

    private static OperationLog Return(string number, Guid merchantId, Guid skuId, string lot, DateOnly expiry, int quantity)
    {
        var operation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = number,
            OperationType = "Return",
            Status = "Confirmed",
            ClientId = merchantId,
            CreatedBy = Guid.NewGuid(),
            CreatedAt = new DateTime(2026, 2, 1),
            ConfirmedAt = new DateTime(2026, 2, 1)
        };
        operation.OperationLines.Add(new OperationLine
        {
            Id = Guid.NewGuid(),
            OperationId = operation.Id,
            SkuId = skuId,
            ProductNameSnapshot = "Product",
            SkuCodeSnapshot = "SKU",
            Section = "Main",
            Quantity = quantity,
            EntryMode = "Pieces",
            LotNumber = lot,
            ExpiryDate = expiry
        });
        return operation;
    }
}
