using System.Globalization;
using System.Text.RegularExpressions;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public static class OperationLineOrdering
{
    public static void Capture(OperationLine line, Sku sku)
    {
        line.ProductIdSnapshot = sku.ProductId;
        line.ProductTypeSnapshot = sku.Product.ProductType;
        line.ColorNameSnapshot = sku.ColorName;
        line.PowerSignSnapshot = sku.PowerSign;
        line.PowerValueSnapshot = sku.PowerValue;
        line.SizeSnapshot = sku.Size;
    }

    public static async Task<IReadOnlyList<OperationLine>> SortAsync(
        IEnumerable<OperationLine> lines, CatalogDbContext catalogDbContext, CancellationToken cancellationToken)
    {
        var all = lines.ToList();
        var legacyIds = all.Where(line => !line.ProductIdSnapshot.HasValue).Select(line => line.SkuId).Distinct().ToArray();
        var catalog = await catalogDbContext.Skus.AsNoTracking()
            .Where(sku => legacyIds.Contains(sku.Id))
            .Select(sku => new { sku.Id, sku.ProductId, sku.Product.ProductType, sku.ColorName, sku.PowerSign, sku.PowerValue, sku.Size })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);
        Guid ProductId(OperationLine line) => line.ProductIdSnapshot ?? (catalog.TryGetValue(line.SkuId, out var sku) ? sku.ProductId : Guid.Empty);
        var productNames = all.Where(line => ProductId(line) != Guid.Empty)
            .GroupBy(ProductId)
            .ToDictionary(group => group.Key, group => group.Select(line => line.ProductNameSnapshot)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).First());

        return all.OrderBy(line => productNames.GetValueOrDefault(ProductId(line)) ?? line.ProductNameSnapshot, StringComparer.OrdinalIgnoreCase)
            .ThenBy(ProductId)
            .ThenBy(line => (line.ProductIdSnapshot.HasValue ? line.ColorNameSnapshot : (catalog.TryGetValue(line.SkuId, out var sku) ? sku.ColorName : null)) ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => VariantValue(line, catalog.TryGetValue(line.SkuId, out var sku) ? sku.ProductType : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.PowerSign : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.PowerValue : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.Size : null).HasValue ? 0 : 1)
            .ThenBy(line => VariantValue(line, catalog.TryGetValue(line.SkuId, out var sku) ? sku.ProductType : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.PowerSign : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.PowerValue : null,
                catalog.TryGetValue(line.SkuId, out sku) ? sku.Size : null))
            .ThenBy(line => (line.ProductIdSnapshot.HasValue ? line.SizeSnapshot : (catalog.TryGetValue(line.SkuId, out var sku) ? sku.Size : null)) ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.SkuCodeSnapshot, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.Id)
            .ToList();
    }

    private static decimal? VariantValue(OperationLine line, string? legacyType, string? legacySign, decimal? legacyPower, string? legacySize)
    {
        var type = line.ProductIdSnapshot.HasValue ? line.ProductTypeSnapshot : legacyType;
        if (string.Equals(type, "Lens", StringComparison.OrdinalIgnoreCase))
        {
            var value = line.ProductIdSnapshot.HasValue ? line.PowerValueSnapshot : legacyPower;
            var sign = line.ProductIdSnapshot.HasValue ? line.PowerSignSnapshot : legacySign;
            return value.HasValue ? (sign == "-" ? -Math.Abs(value.Value) : Math.Abs(value.Value)) : null;
        }
        var size = line.ProductIdSnapshot.HasValue ? line.SizeSnapshot : legacySize;
        var match = Regex.Match(size ?? "", @"(\d+(?:[.,]\d+)?)\s*(ml|kg|g|l)?", RegexOptions.IgnoreCase);
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var numeric)) return null;
        return match.Groups[2].Value.ToLowerInvariant() is "l" or "kg" ? numeric * 1000 : numeric;
    }
}
