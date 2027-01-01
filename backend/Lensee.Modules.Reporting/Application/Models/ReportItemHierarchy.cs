namespace Lensee.Modules.Reporting.Application.Models;

public enum ReportItemGroupingLevel
{
    Product,
    ProductBatch,
    Sku,
    SkuBatch
}

/// <summary>
/// A normalized item detail row used by item-bearing reports and documents.
/// Quantities are physical pieces; boxes and loose pieces remain separately
/// available so a renderer never has to guess the conversion.
/// </summary>
public sealed record ReportItemDetail(
    Guid ProductId,
    string ProductName,
    Guid SkuId,
    string SkuCode,
    string? Variant,
    Guid? LocationId,
    string? LocationName,
    string? LotNumber,
    DateOnly? ExpiryDate,
    int Boxes,
    int BonusQuantity,
    int LoosePieces,
    int PhysicalPieces,
    int? ReservedPieces,
    int? AvailablePieces,
    bool PhysicalPiecesComplete,
    int? ExpectedPieces,
    int? CountedPieces,
    int? VariancePieces,
    decimal? ProductSubtotal,
    decimal? ImportCostTotal,
    decimal? CostTotal,
    decimal? ActualUnitCost,
    decimal? SaleValueTotal,
    string? CostUnit,
    string? CostLayerId,
    bool IsQuarantined = false,
    bool IsBatchUnknown = false,
    bool IsBatchDetail = false,
    int? QuarantinedPieces = null,
    bool HasBatchBalanceMismatch = false);

/// <summary>
/// One row at the selected hierarchy level. Parent rows are produced alone;
/// callers must not append them to child rows in a totals-bearing document.
/// </summary>
public sealed record ReportItemGroup(
    Guid ProductId,
    string ProductName,
    Guid? SkuId,
    string? SkuCode,
    string? Variant,
    Guid? LocationId,
    string? LocationName,
    string? LotNumber,
    DateOnly? ExpiryDate,
    int Boxes,
    int BonusQuantity,
    int LoosePieces,
    int PhysicalPieces,
    int? ReservedPieces,
    int? AvailablePieces,
    bool PhysicalPiecesComplete,
    int? ExpectedPieces,
    int? CountedPieces,
    int? VariancePieces,
    decimal? ProductSubtotal,
    decimal? ImportCostTotal,
    decimal? CostTotal,
    decimal? AverageUnitCost,
    decimal? ActualUnitCost,
    decimal? SaleValueTotal,
    string? CostUnit,
    string? CostLayerId,
    bool CostComplete,
    bool IsQuarantined,
    bool IsBatchUnknown,
    int? QuarantinedPieces,
    bool HasBatchBalanceMismatch);

public static class ReportItemHierarchy
{
    public static bool TryParse(string? value, out ReportItemGroupingLevel level)
    {
        level = value?.Trim().ToLowerInvariant() switch
        {
            "product" => ReportItemGroupingLevel.Product,
            "productbatch" or "product-batch" => ReportItemGroupingLevel.ProductBatch,
            "sku" => ReportItemGroupingLevel.Sku,
            "skubatch" or "sku-batch" => ReportItemGroupingLevel.SkuBatch,
            _ => (ReportItemGroupingLevel)(-1)
        };
        return Enum.IsDefined(level);
    }

    public static string ToQueryValue(this ReportItemGroupingLevel level) => level switch
    {
        ReportItemGroupingLevel.Product => "product",
        ReportItemGroupingLevel.ProductBatch => "productBatch",
        ReportItemGroupingLevel.Sku => "sku",
        ReportItemGroupingLevel.SkuBatch => "skuBatch",
        _ => throw new ArgumentOutOfRangeException(nameof(level))
    };

    public static IReadOnlyList<ReportItemGroup> Group(
        IEnumerable<ReportItemDetail> details,
        ReportItemGroupingLevel level,
        bool groupByLocation = false)
    {
        var source = details.ToArray();
        var keys = source.Select(detail => new GroupKey(
                detail.ProductId,
                level is ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch ? detail.SkuId : null,
                level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch ? detail.LotNumber : null,
                level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch ? detail.ExpiryDate : null,
                groupByLocation || level == ReportItemGroupingLevel.SkuBatch ? detail.LocationId : null,
                level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch,
                level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch && detail.IsQuarantined,
                level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch && detail.IsBatchUnknown))
            .Distinct()
            .ToArray();

        var result = new List<ReportItemGroup>();
        foreach (var key in keys)
        {
            var members = source.Where(detail => key.Matches(detail, level, groupByLocation)).ToArray();
            var costRows = members.Where(detail => detail.CostTotal.HasValue && detail.ActualUnitCost.HasValue).ToArray();
            var costComplete = members.Length > 0 && costRows.Length == members.Length;
            var costsDiffer = costComplete && costRows.Select(detail => (detail.ActualUnitCost, detail.CostUnit))
                .Distinct().Skip(1).Any();

            // Actual costs must remain traceable when the same SKU/batch has
            // different receipt layers. Missing lineage makes the cost
            // unavailable instead of fabricating a combined actual price.
            IEnumerable<IGrouping<string, ReportItemDetail>> layerGroups = level is ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch && costsDiffer
                ? members.GroupBy(detail => detail.CostLayerId ?? $"unresolved:{detail.ActualUnitCost}:{detail.CostUnit}")
                : members.GroupBy(_ => "one");

            foreach (var layer in layerGroups)
            {
                var rows = layer.ToArray();
                var complete = costComplete && rows.All(detail => detail.CostTotal.HasValue && detail.ActualUnitCost.HasValue);
                var totalCost = complete ? rows.Sum(detail => detail.CostTotal!.Value) : (decimal?)null;
                var productSubtotal = rows.All(detail => detail.ProductSubtotal.HasValue) ? rows.Sum(detail => detail.ProductSubtotal!.Value) : (decimal?)null;
                var importCostTotal = rows.All(detail => detail.ImportCostTotal.HasValue) ? rows.Sum(detail => detail.ImportCostTotal!.Value) : (decimal?)null;
                var physicalPieces = rows.Sum(detail => detail.PhysicalPieces);
                var actualUnitCosts = rows.Where(detail => detail.ActualUnitCost.HasValue)
                    .Select(detail => detail.ActualUnitCost!.Value).Distinct().ToArray();
                var actualUnitCost = level is ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch &&
                    complete && actualUnitCosts.Length == 1 ? actualUnitCosts[0] : (decimal?)null;
                var physicalPiecesComplete = rows.All(detail => detail.PhysicalPiecesComplete);
                var averageUnitCost = level is ReportItemGroupingLevel.Product or ReportItemGroupingLevel.ProductBatch &&
                    complete && physicalPiecesComplete && physicalPieces > 0 ? totalCost / physicalPieces : (decimal?)null;
                var first = rows[0];
                result.Add(new ReportItemGroup(
                    key.ProductId, first.ProductName, key.SkuId, key.SkuId.HasValue ? first.SkuCode : null,
                    key.SkuId.HasValue ? first.Variant : null, key.LocationId,
                    key.LocationId.HasValue ? first.LocationName : null,
                    key.IncludeBatch ? key.LotNumber : null, key.IncludeBatch ? key.ExpiryDate : null,
                    rows.Sum(detail => detail.Boxes), rows.Sum(detail => detail.BonusQuantity), rows.Sum(detail => detail.LoosePieces), physicalPieces,
                    rows.All(detail => detail.ReservedPieces.HasValue) ? rows.Sum(detail => detail.ReservedPieces!.Value) : (int?)null,
                    rows.All(detail => detail.AvailablePieces.HasValue) ? rows.Sum(detail => detail.AvailablePieces!.Value) : (int?)null,
                    physicalPiecesComplete,
                    rows.All(detail => detail.ExpectedPieces.HasValue) ? rows.Sum(detail => detail.ExpectedPieces!.Value) : (int?)null,
                    rows.All(detail => detail.CountedPieces.HasValue) ? rows.Sum(detail => detail.CountedPieces!.Value) : (int?)null,
                    rows.All(detail => detail.VariancePieces.HasValue) ? rows.Sum(detail => detail.VariancePieces!.Value) : (int?)null,
                    productSubtotal, importCostTotal, totalCost, averageUnitCost, actualUnitCost,
                    rows.All(detail => detail.SaleValueTotal.HasValue) ? rows.Sum(detail => detail.SaleValueTotal!.Value) : (decimal?)null,
                    actualUnitCost.HasValue ? first.CostUnit : null,
                    costsDiffer ? rows.Select(detail => detail.CostLayerId).Distinct().SingleOrDefault() : null,
                    complete, key.IsQuarantined, key.IsBatchUnknown,
                    rows.All(detail => detail.QuarantinedPieces.HasValue) ? rows.Sum(detail => detail.QuarantinedPieces!.Value) : null,
                    rows.Any(detail => detail.HasBatchBalanceMismatch)));
            }
        }

        return result.OrderBy(row => row.LocationName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => VariantColor(row.Variant), StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => VariantNumber(row.Variant).HasValue ? 0 : 1)
            .ThenBy(row => VariantNumber(row.Variant))
            .ThenBy(row => VariantSize(row.Variant), StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.SkuCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.ExpiryDate)
            .ThenBy(row => row.LotNumber, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.CostLayerId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string VariantColor(string? variant) => variant?.Split('·')[0].Trim() ?? "";

    private static string VariantSize(string? variant) => variant?.Split('·').LastOrDefault()?.Trim() ?? "";

    private static decimal? VariantNumber(string? variant)
    {
        if (string.IsNullOrWhiteSpace(variant)) return null;
        foreach (var part in variant.Split('·').Select(value => value.Trim()))
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^([+-]?\d+(?:[.,]\d+)?)\s*(ml|kg|g|l)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success || !decimal.TryParse(match.Groups[1].Value.Replace(',', '.'),
                    System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number)) continue;
            return match.Groups[2].Value.ToLowerInvariant() is "l" or "kg" ? number * 1000 : number;
        }
        return null;
    }

    private sealed record GroupKey(Guid ProductId, Guid? SkuId, string? LotNumber, DateOnly? ExpiryDate, Guid? LocationId, bool IncludeBatch, bool IsQuarantined, bool IsBatchUnknown)
    {
        public bool Matches(ReportItemDetail detail, ReportItemGroupingLevel level, bool groupByLocation) =>
            ProductId == detail.ProductId &&
            (level is not (ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch) || SkuId == detail.SkuId) &&
            (level is not (ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch) ||
                (string.Equals(LotNumber, detail.LotNumber, StringComparison.Ordinal) && ExpiryDate == detail.ExpiryDate && IsBatchUnknown == detail.IsBatchUnknown)) &&
            (!(groupByLocation || level == ReportItemGroupingLevel.SkuBatch) || LocationId == detail.LocationId) &&
            (level is not (ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch) || IsQuarantined == detail.IsQuarantined);
    }
}
