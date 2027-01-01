using Lensee.Modules.Reporting.Application.Models;
using Xunit;

namespace Lensee.Tests;

public sealed class ReportItemHierarchyTests
{
    [Fact]
    public void SkuGroupsOrderSignedPowersAndNumericSizesBeforeSkuCodes()
    {
        var first = Item(Guid.NewGuid(), "North", "LOT-A");
        var variants = new[] { "+2.00", "-1.00", "-3.00", "250 ml", "1 l" };
        var items = variants.Select((variant, index) => first with
        {
            SkuId = Guid.NewGuid(),
            SkuCode = $"SKU-{5 - index}",
            Variant = $"Blue · {variant}"
        });

        var groups = ReportItemHierarchy.Group(items, ReportItemGroupingLevel.Sku);

        Assert.Equal(new[] { "Blue · -3.00", "Blue · -1.00", "Blue · +2.00", "Blue · 250 ml", "Blue · 1 l" },
            groups.Select(group => group.Variant));
    }

    [Theory]
    [InlineData(ReportItemGroupingLevel.Product)]
    [InlineData(ReportItemGroupingLevel.ProductBatch)]
    [InlineData(ReportItemGroupingLevel.Sku)]
    [InlineData(ReportItemGroupingLevel.SkuBatch)]
    public void StockGroupsKeepLocationsAsTheOuterDimension(ReportItemGroupingLevel level)
    {
        var first = Item(Guid.Parse("11111111-1111-1111-1111-111111111111"), "North", "LOT-A");
        var second = Item(Guid.Parse("22222222-2222-2222-2222-222222222222"), "South", "LOT-A");

        var groups = ReportItemHierarchy.Group([first, second], level, groupByLocation: true);

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { "North", "South" }, groups.Select(group => group.LocationName).ToArray());
    }

    [Fact]
    public void SkuGroupsSplitDifferentActualCostsByReceiptLayer()
    {
        var first = Item(Guid.Parse("11111111-1111-1111-1111-111111111111"), "North", "LOT-A");
        var second = first with { ActualUnitCost = 14m, CostTotal = 140m, CostLayerId = "RECEIPT-2" };

        var groups = ReportItemHierarchy.Group([first, second], ReportItemGroupingLevel.Sku);

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { "RECEIPT-1", "RECEIPT-2" }, groups.Select(group => group.CostLayerId).ToArray());
        Assert.Equal(new decimal?[] { 12m, 14m }, groups.Select(group => group.ActualUnitCost).ToArray());
    }

    private static ReportItemDetail Item(Guid locationId, string locationName, string lotNumber) => new(
        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Sample product",
        Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), "SKU-1", null,
        locationId, locationName, lotNumber, new DateOnly(2028, 1, 31),
        1, 0, 0, 10, 0, 10, true, null, null, null,
        100m, 20m, 120m, 12m, null, "piece", "RECEIPT-1");
}
